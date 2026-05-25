using CytoNiche.Platform.Abstractions.Drivers;
using CytoNiche.Platform.Abstractions.Drivers.IO;
using CytoNiche.Platform.Abstractions.Drivers.Models;
using Microsoft.Extensions.Logging;
using S7.Net;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace CytoNiche.Drivers.SiemensS7
{
    /// <summary>
    /// 基于 S7.Net 的 Siemens S7 驱动实现。
    ///
    /// 关键设计：
    /// 1) 单实例串行化：同一 driver 内所有 Connect/Disconnect/Read/Write 串行执行（调用方无需加锁）
    /// 2) 显式连接：Read/Write 不做隐式 Connect；未连接直接返回 NotConnected
    /// 3) 状态收敛：发现 _plc.IsConnected=false 会主动把 _state 收敛到 Disconnected 并发事件
    /// 4) 事件出锁：ConnectionStateChanged 一律在释放 gate 之后触发，避免死锁/阻塞驱动
    /// 5) 批量对齐：ReadMany 始终等长返回并保持顺序；允许部分点失败但整体 Success
    /// 6) 取消语义正确：ct 用于等待 gate 与底层 async IO；取消不会被“吞掉”成点位错误
    /// </summary>
    public sealed class SiemensS7Driver : IDriver
    {
        public const string DriverTypeConst = "SiemensS7";

        private readonly Plc _plc;   // private readonly 确保该锁只能在本类内部使用，且引用不可变
        private readonly SiemensS7DriverSettings _settings;
        private readonly ILogger<SiemensS7Driver> _logger;
        // 初始计数为 1，最大并发数为 1  确保多线程环境下对 PLC 的访问是串行的
        // SemaphoreSlim 是一个轻量级的异步信号量，用于控制同时访问某资源的线程数
        private readonly SemaphoreSlim _gate = new(1, 1);
        // volatile 关键字保证多线程间对该字段的变更立即可见 DriverConnectionState 是一个枚举,初始值为 Disconnected
        private volatile DriverConnectionState _state = DriverConnectionState.Disconnected;
        //私有嵌套的 record 类型 表示不可变的数据快照  VendorCode：可空的供应商错误代码  sealed 表示禁止派生
        private sealed record LastErrorSnapshot(DriverErrorCode Code, string Message, string? VendorCode);
        // 初始值为“无错误”快照   每次发生错误时会替换为新快照
        private volatile LastErrorSnapshot _lastError = new(DriverErrorCode.None, string.Empty, null);

        // 防止重复释放资源
        private int _disposed;

        // =========================
        // ReadPlan cache (per driver instance)
        // =========================
        private readonly ReadPlanCache _readPlanCache = new();

        /// <summary>
        /// 构造 S7 驱动实例。
        /// 使用 settings 中的 CpuType、IpAddress、Rack、Slot 创建 Plc 实例。
        /// IpAddress 必填，否则抛出 ArgumentException。
        /// </summary>
        public SiemensS7Driver(Guid deviceId, SiemensS7DriverSettings settings, ILogger<SiemensS7Driver> logger)
        {
            _logger = logger;     // 依赖注入的日志记录器
            DeviceId = deviceId;   // 全局唯一标识符，用于标识当前驱动实例关联的具体设备

            _settings = settings; // 配置对象，包含连接 PLC 所需的参数
            if (string.IsNullOrWhiteSpace(_settings.IpAddress))
                throw new ArgumentException("IpAddress is null/empty.", nameof(settings));

            _plc = new Plc(_settings.CpuType, _settings.IpAddress, _settings.Rack, _settings.Slot)  ??
            {
                ReadTimeout = _settings.ReadTimeoutMs,
                WriteTimeout = _settings.WriteTimeoutMs
            };
        }

        public Guid DeviceId { get; }  // 只读属性   Guid：驱动实例的唯一标识符
        public string DriverType => DriverTypeConst;  // 表达式体属性（只读），返回常量 DriverTypeConst 的值
        public DriverConnectionState ConnectionState => _state;

        // 返回一个值元组，而不是直接返回 LastErrorSnapshot 对象
        public (DriverErrorCode Code, string Message, string? VendorCode) LastError
        {
            get
            {
                var snap = _lastError; // volatile read
                return (snap.Code, snap.Message, snap.VendorCode);
            }
        }
        /// <summary>
        // public delegate void EventHandler<TEventArgs>(object? sender, TEventArgs e);
        // object? sender —— 引发事件的对象（通常是 this）,订阅者，可为空
        // TEventArgs e —— 包含事件数据的参数对象
        //ConnectionStateChanged 是一个基于预定义委托 EventHandler<...> 的事件；
        //当事件被触发时，会向订阅者传递一个 DriverConnectionStateChangedEvent 类型的参数对象，内含状态变化的数据。
        /// </summary>
        public event EventHandler<DriverConnectionStateChangedEvent>? ConnectionStateChanged;    

        /// <summary>
        /// 建立与 PLC 的 TCP 连接。
        /// 若已处于 Connected 且 _plc.IsConnected 为 true，直接返回成功。
        /// 连接成功后触发 ConnectionStateChanged(Connected) 事件。
        /// </summary>
        public async ValueTask<DriverResult> ConnectAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed();     // 检查对象是否已被释放

            // 临时列表，用于暂存待触发的事件参数，最后统一触发
            // DriverConnectionStateChangedEvent 是一个事件参数类，它封装了连接状态变化的相关信息
            // 当 ConnectionStateChanged 事件被触发时.这个类的实例会作为参数传递给所有订阅者，让订阅者知道具体发生了什么变化。
            var eventsToRaise = new List<DriverConnectionStateChangedEvent>(capacity: 3);  // 创建一个最多容纳 3 个元素的列表
            // 标记是否成功获取信号量锁，用于 finally 中决定是否释放锁。
            var acquired = false;

            try
            {
                // 获取异步锁
                // WaitAsync(ct):SemaphoreSlim 提供的一个异步方法，用于异步等待进入信号量;ct:外部请求取消，等待提前终止
                // 异步等待获取互斥锁，支持取消操作
                // ConfigureAwait(false)：不强制回到原始上下文，而是在任意可用的线程池线程上继续执行，避免死锁
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;

                if (_state == DriverConnectionState.Connected && _plc.IsConnected)
                    return DriverResult.Success();

                EnqueueState(eventsToRaise, DriverConnectionState.Connecting, DriverErrorCode.None, "Connecting...");

                // 判断是否成功连接
                try
                {
                    // OpenAsync 是一个异步方法，用于启动打开连接的操作,并在完成后触发状态变更事件
                    await _plc.OpenAsync(ct).ConfigureAwait(false);

                    if (_plc.IsConnected)
                    {
                        SetLastError(DriverErrorCode.None, string.Empty, null);
                        EnqueueState(eventsToRaise, DriverConnectionState.Connected, DriverErrorCode.None, "Connected");
                        return DriverResult.Success();
                    }

                    const string msg = "PLC connection failed (OpenAsync returned but IsConnected=false).";
                    SetLastError(DriverErrorCode.ConnectFailed, msg, "IsConnected=false");
                    EnqueueState(eventsToRaise, DriverConnectionState.Faulted, DriverErrorCode.ConnectFailed, msg, "IsConnected=false");
                    return DriverResult.Fail(DriverErrorCode.ConnectFailed, msg, "IsConnected=false");
                }
                // 在连接操作被取消，抛出异常 OperationCanceledException 时触发
                catch (OperationCanceledException)
                {
                    if (_plc.IsConnected)
                    {
                        SetLastError(DriverErrorCode.None, string.Empty, null);
                        EnqueueState(eventsToRaise, DriverConnectionState.Connected, DriverErrorCode.None,
                            "Connect completed (cancellation observed after completion).");
                        return DriverResult.Success();
                    }

                    SetLastError(DriverErrorCode.Canceled, "Connect canceled.", null);
                    EnqueueState(eventsToRaise, DriverConnectionState.Disconnected, DriverErrorCode.Canceled, "Connect canceled.");
                    return DriverResult.Fail(DriverErrorCode.Canceled, "Connect canceled.");
                }
                // 在连接操作抛出非 异常 OperationCanceledException 时 触发
                catch (Exception ex)
                {
                    var (code, message, vendor) = MapException(ex, op: "Connect");

                    SetLastError(code, message, vendor);
                    EnqueueState(eventsToRaise, DriverConnectionState.Faulted, code, message, vendor);

                    return DriverResult.Fail(code, message, vendor);
                }
            }
            catch (OperationCanceledException)
            {
                SetLastError(DriverErrorCode.Canceled, "Connect canceled.", null);
                return DriverResult.Fail(DriverErrorCode.Canceled, "Connect canceled.");
            }
            finally
            {
                if (acquired) _gate.Release(); // 释放锁
                RaiseEvents(eventsToRaise);
            }
        }

        /// <summary>
        /// 关闭与 PLC 的 TCP 连接。
        /// 若已处于 Disconnected 且 _plc.IsConnected 为 false，直接返回成功。
        /// 断开成功后触发 ConnectionStateChanged(Disconnected) 事件。
        /// 
        /// ValueTask<DriverResult>：返回值类型是一种轻量级的异步任务，执行断开连接的操作，最终会产生一个 DriverResult 对象
        /// CancellationToken ct = default：可选的取消令牌，调用方可以传入用于取消断开操作；default 表示如果不传参，使用 CancellationToken.None。
        /// </summary>
        public async ValueTask<DriverResult> DisconnectAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed(); // 检查当前对象是否已被释放（Dispose）

            var eventsToRaise = new List<DriverConnectionStateChangedEvent>(capacity: 3);
            var acquired = false;

            try
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;

                if (_state == DriverConnectionState.Disconnected && !_plc.IsConnected)
                    return DriverResult.Success();

                EnqueueState(eventsToRaise, DriverConnectionState.Disconnecting, DriverErrorCode.None, "Disconnecting...");

                try
                {
                    _plc.Close();

                    SetLastError(DriverErrorCode.None, string.Empty, null);
                    EnqueueState(eventsToRaise, DriverConnectionState.Disconnected, DriverErrorCode.None, "Disconnected");
                    return DriverResult.Success();
                }
                catch (Exception ex)
                {
                    var (code, message, vendor) = MapException(ex, op: "Disconnect");

                    SetLastError(code, message, vendor);

                    EnqueueState(eventsToRaise, DriverConnectionState.Faulted, code, message, vendor);
                    return DriverResult.Fail(code, message, vendor);
                }
            }
            catch (OperationCanceledException)
            {
                SetLastError(DriverErrorCode.Canceled, "Disconnect canceled.", null);
                return DriverResult.Fail(DriverErrorCode.Canceled, "Disconnect canceled.");
            }
            finally
            {
                if (acquired) _gate.Release();
                RaiseEvents(eventsToRaise);
            }
        }

        /// <summary>
        /// 单点读取指定地址的值。
        /// 对 DBD 格式使用 ReadBytesAsync 优化；其余格式走 S7.Net ReadAsync。
        /// 需先 Connect，否则返回 NotConnected。
        /// </summary>
        public async ValueTask<DriverResult<DriverReadValue>> ReadAsync(DriverReadRequest request, CancellationToken ct = default)
        {
            ThrowIfDisposed();   // 确保对象未被释放，再执行后续操作

            if (request is null)
                return DriverResult<DriverReadValue>.Fail(DriverErrorCode.InvalidArgument, "request is null.");

            if (request.Address is null || string.IsNullOrWhiteSpace(request.Address.Address))
                return DriverResult<DriverReadValue>.Fail(DriverErrorCode.InvalidArgument, "address is null/empty.");

            var eventsToRaise = new List<DriverConnectionStateChangedEvent>(capacity: 1);
            var acquired = false;

            try
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;

                // (eventsToRaise):运行时传入的参数
                if (!EnsureConnectedAndConvergeStateIfNeeded(eventsToRaise))
                {
                    SetLastError(DriverErrorCode.NotConnected, "Driver is not connected.", null);
                    return DriverResult<DriverReadValue>.Fail(DriverErrorCode.NotConnected, "Driver is not connected.");
                }

                try
                {
                    // 读取指定地址的数据，自动检测类型，然后将成功结果打包成  DriverResult<DriverReadValue> 返回，以便调用方获取读取值。
                    var value = await ReadValueWithTypeDetectionAsync(request.Address, ct).ConfigureAwait(false);  // 读取，检测类型
                    var rv = new DriverReadValue(request.Address, value, DriverErrorCode.None, string.Empty, null);   // 封装
                    return DriverResult<DriverReadValue>.Success(rv);     // 返回结果
                }
                catch (OperationCanceledException)
                {
                    SetLastError(DriverErrorCode.Canceled, "Read canceled.", null);
                    return DriverResult<DriverReadValue>.Fail(DriverErrorCode.Canceled, "Read canceled.");
                }
                catch (Exception ex)
                {
                    // 将捕获的异常 ex 转化为code, message, vendor，op 参数提供当前操作描述
                    var (code, message, vendor) = MapException(ex, op: $"Read({request.Address.Address})");

                    SetLastError(code, message, vendor);

                    // 未连接状态更新
                    if (IsConnectionClass(code))
                        EnqueueState(eventsToRaise, DriverConnectionState.Disconnected, code, message, vendor);

                    return DriverResult<DriverReadValue>.Fail(code, message, vendor);
                }
            }
            catch (OperationCanceledException)
            {
                SetLastError(DriverErrorCode.Canceled, "Read canceled.", null);
                return DriverResult<DriverReadValue>.Fail(DriverErrorCode.Canceled, "Read canceled.");
            }
            finally
            {
                if (acquired) _gate.Release();
                RaiseEvents(eventsToRaise);
            }
        }

        /// <summary>
        /// 批量读取多个点位，返回与 requests 等长且顺序一致的结果数组。
        /// 按 ReadPlan 分组后逐块 ReadBytesAsync，再用 S7Decoder 解码到各 slot。
        /// 部分点位失败时仍返回 Success，失败点位的 DriverReadValue 带错误码。
        /// </summary>
        public async ValueTask<DriverResult<IReadOnlyList<DriverReadValue>>> ReadManyAsync(
                   IReadOnlyList<DriverReadRequest> requests,
                   CancellationToken ct = default)
        {
            ThrowIfDisposed();

            if (requests is null)
                return DriverResult<IReadOnlyList<DriverReadValue>>.Fail(DriverErrorCode.InvalidArgument, "requests is null.");

            if (requests.Count == 0)    
                return DriverResult<IReadOnlyList<DriverReadValue>>.Success([]);

            var eventsToRaise = new List<DriverConnectionStateChangedEvent>(capacity: 1);
            var acquired = false;

            try
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;

                if (!EnsureConnectedAndConvergeStateIfNeeded(eventsToRaise))
                {
                    SetLastError(DriverErrorCode.NotConnected, "Driver is not connected.", null);
                    return DriverResult<IReadOnlyList<DriverReadValue>>.Fail(DriverErrorCode.NotConnected, "Driver is not connected.");
                }

                // 1) Prepare default result array (must be same length & order)
                var results = new DriverReadValue[requests.Count];

                // 获取所有请求
                // 2) Build or get cached ReadPlan
                //    NOTE: plan includes parse/merge/slot mapping; no IO here.
                ReadPlan plan;   // 声明一个 ReadPlan 类型的变量，用于存储最终得到的读取计划。
                try
                {
                    // 根据传入的多个读取请求（requests）生成一个唯一标识该请求组合的键（planKey）
                    // 通过键（ReadPlanKey）从缓存中获取已构建的读取计划（ReadPlan）
                    var planKey = ReadPlanKey.FromRequests(requests);
                    // 若不存在则根据请求参数、最大块大小和合并间隙动态构建并缓存，以便高效地批量读取数据。
                    // _readPlanCache：一个缓存容器，用于避免重复构建相同的读取计划。
                    // GetOrAdd：原子操作，如果 planKey 对应的计划已存在，直接返回；否则调用提供的委托 () => ReadPlanBuilder.Build(...) 构建新计划并存入缓存。
                    // maxBlockBytes：最大块大小（字节），用于限制单次读取的数据块。mergeGapBytes：合并间隙大小，允许将地址相近、间隔小于该值的小请求合并成一个连续块，减少通信次数。
                    plan = _readPlanCache.GetOrAdd(planKey, () =>
                        ReadPlanBuilder.Build(requests, maxBlockBytes: GetMaxBlockBytes(), mergeGapBytes: GetMergeGapBytes()));
                }
                catch (Exception ex)
                {
                    // If building plan fails, fail fast (this is configuration/format issue, not IO)
                    var msg = $"ReadMany: BuildReadPlan failed. {ex.Message}";
                    SetLastError(DriverErrorCode.InvalidArgument, msg, ex.GetType().Name);

                    for (var i = 0; i < requests.Count; i++)
                    {
                        var addr = requests[i]?.Address ?? new DriverAddress(string.Empty);
                        results[i] = new DriverReadValue(addr, null, DriverErrorCode.InvalidArgument, msg, ex.GetType().Name);
                    }

                    return DriverResult<IReadOnlyList<DriverReadValue>>.Success(results);
                }
                // 读取每个数据块
                // 3) Execute plan: block reads + decode
                var disconnected = false;
                var disconnectMsg = "Disconnected.";

                foreach (var block in plan.Blocks)
                {
                    if (disconnected) break;
                    ct.ThrowIfCancellationRequested();  // 检查取消令牌 ct（CancellationToken）是否已被请求取消。取消了抛出异常

                    byte[]? bytes = null;   // 声明一个可为 null 的字节数组变量 bytes，并初始化为 null
                    try
                    {
                        // 从 PLC 的数据块（Data Block，DB）中读取一段连续地址的原始字节数据
                        // 指定读取的数据类型为数据块 数据块编号 起始字节地址偏移 需要读取的字节长度 取消令牌
                        bytes = await _plc.ReadBytesAsync(DataType.DataBlock, block.Db, block.Start, block.Length, ct).ConfigureAwait(false);

                        // 数据块中的字节长度不够
                        // 从PLC读取的字节数组为空或长度不足，将该块包含的所有原始请求标记为“协议错误”结果，并跳过对该块的数据解析。
                        if (bytes is null || bytes.Length < block.Length)
                        {
                            // Block read returned insufficient bytes -> mark all slots in this block as protocol error
                            // 遍历该块包含的所有槽位。block.SlotIndices 记录该块中包含的所有槽位的索引
                            foreach (var slotIndex in block.SlotIndices)
                            {
                                // 获取槽位引用
                                ref readonly var slot = ref plan.Slots[slotIndex];
                                // 标记对应原始请求的结果为错误
                                // results 数组用于存储每个原始请求的最终结果（按原始请求的索引 RequestIndex 定位）。 为每个受影响的请求创建一个 DriverReadValue 对象
                                // 地址 值为空，无有效数据  错误码，表示协议错误  错误消息  供应商信息
                                results[slot.RequestIndex] = new DriverReadValue(
                                    slot.OriginalAddress, null, DriverErrorCode.ProtocolError, "ReadBytes returned insufficient data.", "InsufficientBytes");
                            }
                            continue;
                        }

                        // AsSpan(0, block.Length) 创建一个只读的 Span<byte>视图，截取该数组从索引 0 开始、长度为 block.Length 的连续内存区域,作为当前块的有效数据窗口。
                        var span = bytes.AsSpan(0, block.Length);

                        // 遍历块包含的所有槽位
                        // Decode each slot from the block buffer
                        foreach (var slotIndex in block.SlotIndices)
                        {
                            ref readonly var slot = ref plan.Slots[slotIndex]; //获取槽位信息（slot）

                            try
                            {
                                // slot.RelOffset：该槽位的数据在当前块缓冲区中的相对起始偏移（字节索引) slot.ByteLength：该槽位需要读取的字节数
                                if (slot.RelOffset < 0 || slot.RelOffset + slot.ByteLength > span.Length)
                                {
                                    results[slot.RequestIndex] = new DriverReadValue(
                                        slot.OriginalAddress,
                                        null,
                                        DriverErrorCode.InternalError,
                                        "Buffer slice out of range.", // 缓冲区切片越界
                                        "SliceOutOfRange");
                                    continue;
                                }

                                // span.Slice(...) 从总缓冲区内切出该槽位对应的子段
                                var slice = span.Slice(slot.RelOffset, slot.ByteLength);
                                // 自定义解码器：将原始字节转换为对应 .NET 类型的对象 val。
                                var val = S7Decoder.Decode(slice, slot.Kind, slot.BitIndex, slot.StringLength);

                                // 成功结果封装.将结果对象存储到 results 数组中由 slot.RequestIndex 指定的索引位置
                                results[slot.RequestIndex] = new DriverReadValue(
                                    slot.OriginalAddress,
                                    val,
                                    DriverErrorCode.None,
                                    string.Empty,
                                    null);
                            }
                            // 任何异常，标记该槽位失败
                            catch (Exception exSlot)
                            {
                                // Slot decode failure is not a transport failure: mark slot error only.
                                results[slot.RequestIndex] = new DriverReadValue(
                                    slot.OriginalAddress,
                                    null,
                                    DriverErrorCode.ProtocolError,
                                    $"Decode failed: {exSlot.Message}",
                                    exSlot.GetType().Name);
                            }
                        }
                    }
                    // 取消读取数据块
                    catch (OperationCanceledException)
                    {
                        SetLastError(DriverErrorCode.Canceled, "ReadMany canceled.", null);
                        throw;
                    }
                    // 其他异常
                    catch (Exception ex)
                    {
                        var (code, message, vendor) = MapException(ex, op: $"ReadMany(Block: DB{block.Db} [{block.Start}..{block.Start + block.Length}))");
                        SetLastError(code, message, vendor);

                        // Mark all slots of this block with the error
                        foreach (var slotIndex in block.SlotIndices)
                        {
                            ref readonly var slot = ref plan.Slots[slotIndex];
                            results[slot.RequestIndex] = new DriverReadValue(
                                slot.OriginalAddress,
                                null,
                                code,
                                message,
                                vendor);
                        }

                        if (IsConnectionClass(code))
                        {
                            EnqueueState(eventsToRaise, DriverConnectionState.Disconnected, code, message, vendor);
                            disconnected = true;
                            disconnectMsg = message;
                        }
                    }
                }

                // 循环遍历所有无效请求，直接为它们生成错误结果并填入结果数组，确保每个原始请求都能获得一个结果
                // 4) Fill any requests that were invalid and thus excluded from plan
                //    (PlanBuilder records these explicitly.)
                foreach (var inv in plan.InvalidRequests)
                {
                    results[inv.RequestIndex] = new DriverReadValue(
                        inv.OriginalAddress,
                        null,
                        inv.ErrorCode,
                        inv.Message,
                        inv.VendorCode);
                }

                // 确保每个原始请求都有对应的结果对象
                // 5) If disconnected mid-way, remaining "not produced" slots should be NotConnected
                if (disconnected)   // 连接断开
                {
                    for (var i = 0; i < results.Length; i++)
                    {
                        //如果结果已经是成功（无错误且值不为 null），则保留原样，跳过
                        // results[i].ErrorCode == DriverErrorCode.None：错误码是 None，表示没有错误（操作成功）。
                        // results[i].Value is not null：读取到的值不为空
                        if (results[i].ErrorCode == DriverErrorCode.None && results[i].Value is not null)
                            continue;

                        // If not assigned yet (default struct?) — but DriverReadValue is a record, so it will be null if not set.
                        // However results is an array of record types: default is null. Handle that.
                        // 如果结果对象本身为 null（从未被赋值），则创建一个 NotConnected 错误结果
                        if (results[i] is null)
                        {
                            var addr = requests[i]?.Address ?? new DriverAddress(string.Empty);
                            results[i] = new DriverReadValue(addr, null, DriverErrorCode.NotConnected, disconnectMsg, "Disconnected");
                        }
                    }
                }
                else
                {
                    // 没有断开连接，仍有 null 结果，则标记为 InternalError
                    // Ensure no null entries (shouldn't happen unless request was invalid and not recorded)
                    for (var i = 0; i < results.Length; i++)
                    {
                        if (results[i] is null)
                        {
                            var addr = requests[i]?.Address ?? new DriverAddress(string.Empty);
                            results[i] = new DriverReadValue(addr, null, DriverErrorCode.InternalError, "Result not produced.", "MissingResult");
                        }
                    }
                }

                return DriverResult<IReadOnlyList<DriverReadValue>>.Success(results);
            }
            catch (OperationCanceledException)   // 取消读取
            {
                SetLastError(DriverErrorCode.Canceled, "ReadMany canceled.", null);
                return DriverResult<IReadOnlyList<DriverReadValue>>.Fail(DriverErrorCode.Canceled, "ReadMany canceled.");
            }
            finally
            {
                if (acquired) _gate.Release(); // 释放锁
                RaiseEvents(eventsToRaise);
            }
        }



        /// <summary>
        /// 获取单次 ReadBytes 的最大字节数。
        /// 受 S7 PDU 限制，默认 200。
        /// 可由 Settings.MaxReadBlockBytes 覆盖。
        /// </summary>
        private int GetMaxBlockBytes()
        {
            // Correct approach: make it configurable; 200 is conservative.
            // If you later want, implement adaptive PDU discovery and store here.
            const int fallback = 200;
            return _settings.MaxReadBlockBytes > 0 ? _settings.MaxReadBlockBytes : fallback;
        }

        /// <summary>
        /// 获取合并相邻块时的最大间隙字节数。
        /// 间隙小于等于此值时允许合并，减少 ReadBytes 调用次数。
        /// 默认 4，可由 Settings.ReadMergeGapBytes 覆盖。
        /// </summary>
        private int GetMergeGapBytes()
        {
            // Merge small gaps to reduce IO calls; 0~8 is common.
            const int fallback = 4;
            return _settings.ReadMergeGapBytes >= 0 ? _settings.ReadMergeGapBytes : fallback;
        }


        /// <summary>
        /// 单点写入：将 value 写入指定 PLC 地址。
        /// 调用 S7.Net WriteAsync，支持 Bool、Word、Real 等类型。
        /// 需先 Connect，否则返回 NotConnected。
        /// </summary>
        public async ValueTask<DriverResult> WriteAsync(DriverWriteRequest request, CancellationToken ct = default)
        {
            ThrowIfDisposed();

            if (request is null)
                return DriverResult.Fail(DriverErrorCode.InvalidArgument, "request is null.");

            if (request.Address is null || string.IsNullOrWhiteSpace(request.Address.Address))
                return DriverResult.Fail(DriverErrorCode.InvalidArgument, "address is null/empty.");

            if (request.Value is null)
                return DriverResult.Fail(DriverErrorCode.InvalidArgument, "value is null.");

            var eventsToRaise = new List<DriverConnectionStateChangedEvent>(capacity: 1);
            var acquired = false;

            try
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false); // 加锁
                acquired = true;

                if (!EnsureConnectedAndConvergeStateIfNeeded(eventsToRaise))   // 正常连接
                {
                    SetLastError(DriverErrorCode.NotConnected, "Driver is not connected.", null);
                    return DriverResult.Fail(DriverErrorCode.NotConnected, "Driver is not connected.");
                }

                // 写入
                try
                {
                    await _plc.WriteAsync(request.Address.Address, request.Value, ct).ConfigureAwait(false);
                    return DriverResult.Success();
                }
                catch (OperationCanceledException)
                {
                    SetLastError(DriverErrorCode.Canceled, "Write canceled.", null);
                    return DriverResult.Fail(DriverErrorCode.Canceled, "Write canceled.");
                }
                catch (Exception ex)
                {
                    var (code, message, vendor) = MapException(ex, op: $"Write({request.Address.Address})");

                    SetLastError(code, message, vendor);

                    if (IsConnectionClass(code))
                        EnqueueState(eventsToRaise, DriverConnectionState.Disconnected, code, message, vendor);

                    return DriverResult.Fail(code, message, vendor);
                }
            }
            catch (OperationCanceledException)
            {
                SetLastError(DriverErrorCode.Canceled, "Write canceled.", null);
                return DriverResult.Fail(DriverErrorCode.Canceled, "Write canceled.");
            }
            finally
            {
                if (acquired) _gate.Release();
                RaiseEvents(eventsToRaise);
            }
        }

        /// <summary>
        /// 批量写入多个点位，逐个调用 WriteAsync。
        /// 支持部分成功：部分失败时返回 PartialFailure，并汇总错误列表。
        /// 若因断开导致全部失败，返回 Disconnected。
        /// </summary>
        public async ValueTask<DriverResult> WriteManyAsync(IReadOnlyList<DriverWriteRequest> requests, CancellationToken ct = default)
        {
            ThrowIfDisposed();

            if (requests is null)
                return DriverResult.Fail(DriverErrorCode.InvalidArgument, "requests is null.");

            if (requests.Count == 0)
                return DriverResult.Success();

            var eventsToRaise = new List<DriverConnectionStateChangedEvent>(capacity: 1);
            var acquired = false;

            try
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;

                if (!EnsureConnectedAndConvergeStateIfNeeded(eventsToRaise))
                {
                    SetLastError(DriverErrorCode.NotConnected, "Driver is not connected.", null);
                    return DriverResult.Fail(DriverErrorCode.NotConnected, "Driver is not connected.");
                }

                var errors = new List<string>(capacity: 8);

                var worst = DriverErrorCode.None;
                var disconnected = false;
                var disconnectMsg = "Aborted due to disconnect.";
                var disconnectCode = DriverErrorCode.None;

                var executed = 0;
                var success = 0;

                for (var i = 0; i < requests.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();    // 检查取消令牌 ct（CancellationToken）是否已被请求取消。取消了抛出异常

                    var req = requests[i];

                    if (disconnected)   
                    {
                        errors.Add($"[{i}] Skipped (disconnected): {req?.Address?.Address}");
                        worst = MaxSeverity(worst, DriverErrorCode.NotConnected);
                        continue;
                    }

                    if (req?.Address is null || string.IsNullOrWhiteSpace(req.Address.Address))
                    {
                        errors.Add($"[{i}] Invalid address.");
                        worst = MaxSeverity(worst, DriverErrorCode.InvalidArgument);
                        continue;
                    }

                    if (req.Value is null)
                    {
                        errors.Add($"[{i}] {req.Address.Address} -> InvalidArgument: value is null.");
                        worst = MaxSeverity(worst, DriverErrorCode.InvalidArgument);
                        continue;
                    }

                    executed++;

                    //写入
                    try
                    {
                        await _plc.WriteAsync(req.Address.Address, req.Value, ct).ConfigureAwait(false);
                        success++;
                    }
                    catch (OperationCanceledException)
                    {
                        SetLastError(DriverErrorCode.Canceled, "WriteMany canceled.", null);
                        throw;
                    }
                    catch (Exception exPoint)
                    {
                        var (code, message, vendor) = MapException(exPoint, op: $"Write({req.Address.Address})");

                        errors.Add($"[{i}] {req.Address.Address} -> {code}: {message}");
                        worst = MaxSeverity(worst, code);

                        SetLastError(code, message, vendor);

                        if (IsConnectionClass(code))
                        {
                            EnqueueState(eventsToRaise, DriverConnectionState.Disconnected, code, message, vendor);
                            disconnected = true;
                            disconnectMsg = message;
                            disconnectCode = code;
                        }
                    }
                }

                if (errors.Count == 0)
                    return DriverResult.Success();

                if (disconnected && success == 0 && disconnectCode != DriverErrorCode.None)
                {
                    return DriverResult.Fail(
                        disconnectCode,
                        $"WriteMany failed due to disconnect (no successful writes). Reason: {disconnectMsg}",
                        "Disconnected");
                }

                var prefix = disconnected
                    ? $"WriteMany partial failure (disconnected, worst={worst}, executed={executed}, success={success}): "
                    : $"WriteMany partial failure (worst={worst}, executed={executed}, success={success}): ";

                return DriverResult.Fail(
                    DriverErrorCode.PartialFailure,
                    prefix + string.Join(" | ", errors) + (disconnected ? $" | DisconnectReason: {disconnectMsg}" : string.Empty));
            }
            catch (OperationCanceledException)
            {
                SetLastError(DriverErrorCode.Canceled, "WriteMany canceled.", null);
                return DriverResult.Fail(DriverErrorCode.Canceled, "WriteMany canceled.");
            }
            finally
            {
                if (acquired) _gate.Release();
                RaiseEvents(eventsToRaise);
            }
        }

        /// <summary>
        /// 健康检查：探测 PLC 连接是否正常。
        /// 若配置了 HealthCheckAddress，则读取该点；否则仅检查 _plc.IsConnected。
        /// Timeout 等错误会更新 LastError，但不一定改变 ConnectionState。
        /// </summary>
        public async ValueTask<DriverResult> HealthCheckAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed();

            var eventsToRaise = new List<DriverConnectionStateChangedEvent>(capacity: 1);
            var acquired = false;

            try
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;

                if (!EnsureConnectedAndConvergeStateIfNeeded(eventsToRaise))
                {
                    SetLastError(DriverErrorCode.NotConnected, "Driver is not connected.", null);
                    return DriverResult.Fail(DriverErrorCode.NotConnected, "Driver is not connected.");
                }

                // 健康检查地址不为空
                if (!string.IsNullOrWhiteSpace(_settings.HealthCheckAddress))
                {
                    try
                    {
                        // _ = await ...：丢弃等待任务的结果（_ 是弃元符号）  _plc.ReadAsync(...)：异步读取指定地址的数据
                        _ = await _plc.ReadAsync(_settings.HealthCheckAddress, ct).ConfigureAwait(false);
                        return DriverResult.Success();
                    }
                    catch (OperationCanceledException)
                    {
                        SetLastError(DriverErrorCode.Canceled, "HealthCheck canceled.", null);
                        return DriverResult.Fail(DriverErrorCode.Canceled, "HealthCheck canceled.");
                    }
                    catch (Exception ex)
                    {
                        // 1. 将捕获的异常映射为驱动定义的错误码、消息和供应商信息
                        var (code, message, vendor) = MapException(ex, op: $"HealthCheck(Read:{_settings.HealthCheckAddress})");

                        // 2. 记录最后一次错误信息（供外部查询）
                        SetLastError(code, message, vendor);

                        // 3. 根据错误码分类，决定是否更新连接状态
                        if (IsConnectionClass(code))
                            // 连接类错误（如网络断开、PLC离线）→ 状态变为 Disconnected
                            EnqueueState(eventsToRaise, DriverConnectionState.Disconnected, code, message, vendor);
                        else if (code == DriverErrorCode.Timeout)
                        {
                            // 不强制改变状态（仍可能是短时抖动），但 LastError 已更新
                        }
                        else
                            // 其他协议/内部错误 → 状态变为 Faulted（故障）
                            EnqueueState(eventsToRaise, DriverConnectionState.Faulted, code, message, vendor);

                        return DriverResult.Fail(code, message, vendor);
                    }
                }

                // 降级：只检查 IsConnected
                if (_plc.IsConnected)
                    return DriverResult.Success();   // 早期返回写法

                var msg = "HealthCheck: IsConnected=false";
                SetLastError(DriverErrorCode.NotConnected, msg, "IsConnected=false");
                EnqueueState(eventsToRaise, DriverConnectionState.Disconnected, DriverErrorCode.NotConnected, msg, "IsConnected=false");
                return DriverResult.Fail(DriverErrorCode.NotConnected, msg, "IsConnected=false");
            }
            catch (OperationCanceledException)
            {
                SetLastError(DriverErrorCode.Canceled, "HealthCheck canceled.", null);
                return DriverResult.Fail(DriverErrorCode.Canceled, "HealthCheck canceled.");
            }
            finally
            {
                if (acquired) _gate.Release();
                RaiseEvents(eventsToRaise);
            }
        }

        /// <summary>
        /// 释放驱动实例。
        /// 等待当前 IO 完成后关闭 PLC 连接，释放 gate。
        /// 仅允许调用一次，重复调用无副作用。
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            //Interlocked.Exchange(ref _disposed, 1) 将 _disposed 原子地设置为 1，并返回原来的值。如果原来的值已经是 1，说明之前已经执行过释放逻辑，则直接 return，避免重复释放
            // 原子操作 是指不可被中断的一个或一系列操作.原子性 是原子操作这一特性的名称，常用于多线程编程中，用来保证对共享数据的操作不会因为线程切换而导致数据不一致。
            // 常见的原子操作:Interlocked 类提供的方法：Increment、Decrement、Exchange、CompareExchange 等;volatile 关键字;lock / Monitor：将代码块变成原子区域(通过互斥锁实现)
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            var eventsToRaise = new List<DriverConnectionStateChangedEvent>(capacity: 2);

            try
            {
                // 等待所有在途 IO 完成，再关闭 plc / 释放 gate
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);

                try
                {
                    if (_plc.IsConnected)
                    {
                        EnqueueState(eventsToRaise, DriverConnectionState.Disconnecting, DriverErrorCode.None, "Disposing: disconnecting...");
                        _plc.Close();
                    }

                    SetLastError(DriverErrorCode.None, string.Empty, null);
                    EnqueueState(eventsToRaise, DriverConnectionState.Disconnected, DriverErrorCode.None, "Disposed");
                }
                catch (Exception ex)
                {
                    var (code, message, vendor) = MapException(ex, op: "Dispose(Disconnect)");
                    SetLastError(code, message, vendor);
                    EnqueueState(eventsToRaise, DriverConnectionState.Faulted, code, message, vendor);
                }
                finally
                {
                    _gate.Release();  // 释放锁，（让其他等待对象进入）
                }
            }
            finally
            {
                RaiseEvents(eventsToRaise);
                _gate.Dispose();   // 释放锁对象（销毁信号量）
            }
        }


        /// <summary>
        /// 检查是否已 Dispose。  检查对象是否已被释放
        /// 若已 Dispose 则抛出 ObjectDisposedException。
        /// 所有公共方法在入口处调用。
        /// </summary>
        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) == 1) // Volatile.Read 会插入一个内存屏障，确保从主内存中读取最新的值,而不是从缓存中读取值
                // 当异常被抛出时，调用者会收到一个 ObjectDisposedException，其 ObjectName 属性将被设置为 "SiemensS7Driver"
                // 如果以后重命名类（例如改为 S7Driver），nameof 会自动更新，硬编码字符串不会。
                throw new ObjectDisposedException(nameof(SiemensS7Driver));
        }

        /// <summary>
        /// 更新 LastError 快照。
        /// 使用 Interlocked.Exchange 保证线程可见性。
        /// 供异常处理后记录最近一次错误。
        /// </summary>
        private void SetLastError(DriverErrorCode code, string message, string? vendor)
        {  
            Interlocked.Exchange(ref _lastError, new LastErrorSnapshot(code, message, vendor));  // Interlocked:原子性的更改
        }

        /// <summary>
        /// 确保驱动已连接且状态一致。
        /// 若 _state 不为 Connected 返回 false；若 _plc.IsConnected 为 false，收敛到 Disconnected 并排队事件。
        /// 返回 true 表示可继续 IO。
        /// </summary>
        private bool EnsureConnectedAndConvergeStateIfNeeded(List<DriverConnectionStateChangedEvent> eventsToRaise)
        {
            // _state 是驱动自己的逻辑标志，_plc.IsConnected 是真实的物理连接状态
            if (_state != DriverConnectionState.Connected)
                return false;

            if (_plc.IsConnected)
                return true;

            var msg = "PLC socket disconnected (IsConnected=false).";
            SetLastError(DriverErrorCode.NotConnected, msg, "IsConnected=false");
            EnqueueState(eventsToRaise, DriverConnectionState.Disconnected, DriverErrorCode.NotConnected, msg, "IsConnected=false");
            return false;
        }

        /// <summary>
        /// 在 gate 临界区内排队 ConnectionStateChanged 事件。
        /// 不直接触发，由 RaiseEvents 在释放 gate 后统一触发。
        /// 避免在持有 gate 时执行事件处理导致死锁。
        /// </summary>
        // 立即更新内部状态，同时将状态变更事件参数添加到指定列表
        private void EnqueueState(
            List<DriverConnectionStateChangedEvent> eventsToRaise,
            DriverConnectionState newState,
            DriverErrorCode errorCode,
            string message,
            string? vendorCode = null)
        {
            _state = newState;   // 更新驱动内部状态字段 _state 更新为新状态
            eventsToRaise.Add(new DriverConnectionStateChangedEvent(DeviceId, newState, errorCode, message, vendorCode));
        }

        /// <summary>
        /// 在释放 gate 后触发已排队的 ConnectionStateChanged 事件。
        /// 遍历 eventsToRaise，逐一 Invoke 订阅者。
        /// 订阅者抛出异常时仅记录日志，不中断其他订阅者。  
        /// </summary>
        //将之前暂存（通过 EnqueueState 收集）的待触发事件，按照它们被添加的顺序，依次、稳定（每个事件独立处理）地触发执行。
        //  EnqueueState：负责添加事件参数到列表（eventsToRaise.Add(...)）。
        // RaiseEvents：负责触发列表中已有的事件（handler.Invoke(...)）。
        private void RaiseEvents(List<DriverConnectionStateChangedEvent> eventsToRaise)
        {
            // 1. 如果没有待触发的事件，直接返回
            if (eventsToRaise.Count == 0) return;

            // 2. 获取事件委托的快照（避免在触发过程中委托被修改导致 null）
            var handler = ConnectionStateChanged;
            if (handler is null) return;

            // 3. 遍历所有待触发的事件参数
            foreach (var ev in eventsToRaise)
            {
                try
                {
                    // 调用事件委托，传入发送者（this）和事件参数
                    handler.Invoke(this, ev);
                }
                catch (Exception ex)
                {
                    // 捕获单个订阅者的异常，避免影响其他订阅者，并记录日志
                    _logger.LogWarning($"连接状态变更处理异常，ex: {ex}");
                }
            }
        }

        /// <summary>
        /// 单点读取，按地址格式选择读取方式。
        /// DBD 格式使用 ReadBytesAsync 读 4 字节再转 float；其余格式走 _plc.ReadAsync。
        /// 仅 ReadAsync 单点读时使用，ReadMany 走 ReadPlan + S7Decoder。
        /// </summary>
        private async ValueTask<object?> ReadValueWithTypeDetectionAsync(DriverAddress driverAddress, CancellationToken ct)
        {
            var address = driverAddress.Address;
            var m = S7AddressPatterns.Dbd.Match(address);
            if (!m.Success)
                return await _plc.ReadAsync(address, ct).ConfigureAwait(false);

            // 验证并解析 PLC 的 DBD 地址字符串，提取出 DB 编号和字节偏移量，若格式错误则抛出
            // int.TryParse(...)：尝试将字符串(DB 编号、字节偏移量)转换为整数;
            // out :从方法中输出一个值,var dbNumber 是在 out 位置声明一个隐式类型局部变量,如果转换成功，转换后的整数值会存入 dbNumber 变量
            if (!int.TryParse(m.Groups[1].Value, out var dbNumber) ||
                !int.TryParse(m.Groups[2].Value, out var byteOffset))
            {
                throw new ArgumentException($"Invalid DBD address: '{address}'.", nameof(address));
            }

            // 检查 DBD 地址的字节偏移量是否为偶数（即字对齐）,西门子 S7 协议中双字（DBD）的偏移量必须从偶数字节开始。
            // 0x1 是二进制 0001，用于提取 byteOffset 的最低位（最右边的二进制位）
            if ((byteOffset & 0x1) != 0)
                throw new ArgumentException($"Invalid DBD offset (must be even): '{address}'.", nameof(address));

            var bytes = await _plc.ReadBytesAsync(DataType.DataBlock, dbNumber, byteOffset, 4, ct).ConfigureAwait(false);
            if (bytes is null || bytes.Length != 4)
                throw new InvalidOperationException($"Failed to read REAL from '{address}': expected 4 bytes, got {bytes?.Length ?? 0}.");

            var kind = ResolveSingleReadKind(driverAddress.DataType);
            // S7Decoder.Decode 是一个自定义的静态解码方法，用于将从西门子 PLC 读取到的原始字节数组（bytes）按照指定的数据类型（kind）转换为 .NET 中的对应值
            return S7Decoder.Decode(bytes, kind, bitIndex: null, stringLength: null);
        }

        private static S7ValueKind ResolveSingleReadKind(string? dataType)
        {
            if (string.IsNullOrWhiteSpace(dataType))
                return S7ValueKind.Real;

            return dataType.Trim().ToLowerInvariant() switch
            {
                "uint32" or "dword" or "udint" => S7ValueKind.UInt32,
                "int32" or "dint" or "long" => S7ValueKind.Int32,
                "real" or "float" or "single" => S7ValueKind.Real,
                _ => S7ValueKind.Real
            };
        }

        /// <summary>
        /// 判断是否为连接相关错误。
        /// 仅 NotConnected 和 ConnectFailed 返回 true。
        /// 用于决定是否触发 Disconnected 事件并中断后续 IO。
        /// </summary>
        private static bool IsConnectionClass(DriverErrorCode code)
            => code is DriverErrorCode.NotConnected or DriverErrorCode.ConnectFailed;

        /// <summary>
        /// 将异常映射为 (DriverErrorCode, Message, VendorCode)。
        /// SocketException 按 SocketError 映射；TimeoutException 映射为 Timeout；Plc/S7 相关映射为 ProtocolError。
        /// op 参数用于拼接到消息中，标识发生错误的操作。
        /// </summary>
        private static (DriverErrorCode Code, string Message, string? VendorCode) MapException(Exception ex, string op)
        {
            switch (ex)
            {
                case SocketException se:
                    {
                        var code = MapSocketError(se.SocketErrorCode);
                        return (
                            code,
                            $"{op}: Socket error {se.SocketErrorCode}. {se.Message}",
                            se.SocketErrorCode.ToString()
                        );

                        static DriverErrorCode MapSocketError(SocketError err) => err switch
                        {
                            SocketError.TimedOut => DriverErrorCode.Timeout,

                            SocketError.NotConnected => DriverErrorCode.NotConnected,
                            SocketError.ConnectionReset => DriverErrorCode.NotConnected,
                            SocketError.ConnectionAborted => DriverErrorCode.NotConnected,
                            SocketError.Shutdown => DriverErrorCode.NotConnected,
                            SocketError.NetworkDown => DriverErrorCode.NotConnected,
                            SocketError.NetworkReset => DriverErrorCode.NotConnected,
                            SocketError.HostDown => DriverErrorCode.NotConnected,

                            SocketError.HostUnreachable => DriverErrorCode.ConnectFailed,
                            SocketError.NetworkUnreachable => DriverErrorCode.ConnectFailed,
                            SocketError.ConnectionRefused => DriverErrorCode.ConnectFailed,
                            SocketError.AddressNotAvailable => DriverErrorCode.ConnectFailed,
                            SocketError.HostNotFound => DriverErrorCode.ConnectFailed,
                            SocketError.TryAgain => DriverErrorCode.ConnectFailed,

                            SocketError.OperationAborted => DriverErrorCode.ConnectFailed,

                            _ => DriverErrorCode.ConnectFailed
                        };
                    }

                case TimeoutException:
                    return (DriverErrorCode.Timeout, $"{op}: Timeout. {ex.Message}", null);

                case OperationCanceledException:
                    return (DriverErrorCode.Canceled, $"{op}: Canceled.", null);

                default:
                    {
                        var typeName = ex.GetType().Name;

                        if (typeName.Contains("Plc", StringComparison.OrdinalIgnoreCase) ||
                            typeName.Contains("S7", StringComparison.OrdinalIgnoreCase))
                        {
                            return (DriverErrorCode.ProtocolError, $"{op}: PLC/Protocol error. {ex.Message}", typeName);
                        }

                        return (DriverErrorCode.InternalError, $"{op}: {ex.Message}", typeName);
                    }
            }
        }

        /// <summary>
        /// 取两个错误码中更严重的。
        /// 按 Rank 比较：InternalError > ProtocolError > Timeout > ConnectFailed > NotConnected > ...
        /// 用于 WriteMany 等批量操作汇总 worst 错误。
        /// </summary>
        private static DriverErrorCode MaxSeverity(DriverErrorCode a, DriverErrorCode b)
        {
            return Rank(a) >= Rank(b) ? a : b;

            static int Rank(DriverErrorCode c) => c switch
            {
                DriverErrorCode.InternalError => 600,
                DriverErrorCode.ProtocolError => 500,
                DriverErrorCode.Timeout => 400,
                DriverErrorCode.ConnectFailed => 350,
                DriverErrorCode.NotConnected => 300,
                DriverErrorCode.InvalidArgument => 200,
                DriverErrorCode.PartialFailure => 150,
                DriverErrorCode.Canceled => 100,
                DriverErrorCode.None => 0,
                _ => 50
            };
        }
    }

    /// <summary>
    /// S7 地址解析正则，统一复用避免重复定义。
    /// 包含 Dbx（DBXy.z）、Dbb（DBBy）、Dbw（DBWy）、Dbd（DBDy）。
    /// ReadPlanBuilder 与 ReadValueWithTypeDetectionAsync 均使用此类。
    /// </summary>
    internal static class S7AddressPatterns
    {
        public static readonly Regex Dbx = new(@"^\s*DB\s*(\d+)\s*\.\s*DBX\s*(\d+)\s*\.\s*(\d+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        public static readonly Regex Dbb = new(@"^\s*DB\s*(\d+)\s*\.\s*DBB\s*(\d+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        public static readonly Regex Dbw = new(@"^\s*DB\s*(\d+)\s*\.\s*DBW\s*(\d+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        public static readonly Regex Dbd = new(@"^\s*DB\s*(\d+)\s*\.\s*DBD\s*(\d+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }

    /// <summary>
    /// 批量读取计划：描述如何将 requests 映射为块读取与解码。
    /// 包含 Blocks（需执行的 ReadBytes 块）、Slots（每点与块内偏移的映射）、InvalidRequests。
    /// 由 ReadPlanBuilder.Build 生成，可被 ReadPlanCache 缓存。
    /// </summary>
    internal sealed record ReadPlan(
        IReadOnlyList<BlockRead> Blocks,
        Slot[] Slots,
        InvalidRequest[] InvalidRequests);

    /// <summary>
    /// 无法解析或无效的读请求。
    /// 由 ReadPlanBuilder 在构建时记录，包含 RequestIndex、OriginalAddress、ErrorCode、Message。
    /// 最终会填入 results 对应位置，表示该点读取失败。
    /// </summary>
    internal readonly struct InvalidRequest
    {
        public required int RequestIndex { get; init; }
        public required DriverAddress OriginalAddress { get; init; }
        public required DriverErrorCode ErrorCode { get; init; }
        public required string Message { get; init; }
        public required string? VendorCode { get; init; }
    }

    /// <summary>
    /// 一次 ReadBytes 调用所对应的块。
    /// 包含 DB 号、起始字节偏移、读取长度、以及属于该块的 Slot 索引数组。
    /// 执行时对每个 Block 调用 ReadBytesAsync(db, start, length)，再从缓冲区解码各 Slot。
    /// </summary>
    internal readonly struct BlockRead
    {
        public required int Db { get; init; }
        public required int Start { get; init; }
        public required int Length { get; init; }

        // Indices into plan.Slots[] belonging to this block
        public required int[] SlotIndices { get; init; }
    }

    /// <summary>
    /// 读计划中的单点：对应一个 requests 中的请求。
    /// 包含 RequestIndex、原始地址、DB/绝对偏移/相对偏移/字节长度、Kind、BitIndex、StringLength。
    /// 解码时根据 RelOffset 和 ByteLength 从块缓冲区切片，再用 S7Decoder 解析。
    /// </summary>
    internal readonly struct Slot
    {
        public required int RequestIndex { get; init; }
        public required DriverAddress OriginalAddress { get; init; }

        public required int Db { get; init; }
        public required int AbsOffset { get; init; }

        public required int RelOffset { get; init; }
        public required int ByteLength { get; init; }

        public required S7ValueKind Kind { get; init; }
        public required int? BitIndex { get; init; }
        public required int? StringLength { get; init; }
    }

    /// <summary>
    /// S7 值类型，用于解析 ReadBytes 返回的缓冲区。
    /// 覆盖 Bool、Byte、UInt16、Int16、UInt32、Int32、Real、String。
    /// 与 DriverAddress.DataType 和 ResolveKind 配合使用。
    /// </summary>
    internal enum S7ValueKind
    {
        Bool,
        Byte,
        UInt16,
        Int16,
        UInt32,
        Int32,
        Real,
        String // S7 string (optional)
    }

    /// <summary>
    /// 根据读请求构建 ReadPlan。
    /// 解析地址、按 DB 分组、按 mergeGapBytes 合并相邻块，单块不超过 maxBlockBytes。
    /// 支持 Bool、Byte、Word、Int16、Real、String 等类型。
    /// </summary>
    internal static class ReadPlanBuilder
    {
        /// <summary>
        /// 构建 ReadPlan。解析所有 requests，按 DB 分组。
        /// 相邻块若间隙不超过 mergeGapBytes 且合并后不超过 maxBlockBytes 则合并。
        /// 返回 Blocks、Slots、InvalidRequests。
        /// </summary>
        public static ReadPlan Build(
            IReadOnlyList<DriverReadRequest> requests,
            int maxBlockBytes,
            int mergeGapBytes)
        {
            if (maxBlockBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBlockBytes));
            if (mergeGapBytes < 0) mergeGapBytes = 0;

            // Collect slots per DB
            var perDb = new Dictionary<int, List<(int requestIndex, DriverAddress addr, int offset, int len, S7ValueKind kind, int? bit, int? strLen)>>(
                capacity: 8);

            var invalid = new List<InvalidRequest>(capacity: 8);

            for (var i = 0; i < requests.Count; i++)
            {
                var req = requests[i];
                var addr = req?.Address;

                if (addr is null || string.IsNullOrWhiteSpace(addr.Address))
                {
                    invalid.Add(new InvalidRequest
                    {
                        RequestIndex = i,
                        OriginalAddress = addr ?? new DriverAddress(string.Empty),
                        ErrorCode = DriverErrorCode.InvalidArgument,
                        Message = "Invalid address.",
                        VendorCode = null
                    });
                    continue;
                }

                if (!TryParseS7DbAddress(addr.Address, out var db, out var byteOffset, out var bitIndex, out var inferredLen, out var inferredKind))
                {
                    invalid.Add(new InvalidRequest
                    {
                        RequestIndex = i,
                        OriginalAddress = addr,
                        ErrorCode = DriverErrorCode.InvalidArgument,
                        Message = $"Unsupported/invalid S7 address: '{addr.Address}'.",
                        VendorCode = "ParseFailed"
                    });
                    continue;
                }

                var kind = ResolveKind(addr.DataType, inferredKind);
                var len = ResolveLength(kind, inferredLen, addr.DataType);

                // For Bool, we always read 1 byte and use bitIndex
                if (kind == S7ValueKind.Bool)
                {
                    if (bitIndex is null)
                    {
                        invalid.Add(new InvalidRequest
                        {
                            RequestIndex = i,
                            OriginalAddress = addr,
                            ErrorCode = DriverErrorCode.InvalidArgument,
                            Message = $"Bool requires DBX with bit index: '{addr.Address}'.",
                            VendorCode = "MissingBitIndex"
                        });
                        continue;
                    }
                    len = 1;
                }

                // For String, we allow DataType like "String(16)" or "String:16"
                int? strLen = null;
                if (kind == S7ValueKind.String)
                {
                    strLen = ParseStringLength(addr.DataType);
                    if (strLen is null || strLen <= 0)
                    {
                        invalid.Add(new InvalidRequest
                        {
                            RequestIndex = i,
                            OriginalAddress = addr,
                            ErrorCode = DriverErrorCode.InvalidArgument,
                            Message = $"String requires length in DataType, e.g. 'String(16)'. Address='{addr.Address}'.",
                            VendorCode = "MissingStringLength"
                        });
                        continue;
                    }

                    // S7 string common layout: [maxLen][curLen][data...]
                    // This driver assumes read bytes = 2 + maxLen.
                    len = 2 + strLen.Value;
                }

                if (!perDb.TryGetValue(db, out var list))
                {
                    list = new List<(int, DriverAddress, int, int, S7ValueKind, int?, int?)>(capacity: 64);
                    perDb[db] = list;
                }

                list.Add((i, addr, byteOffset, len, kind, bitIndex, strLen));
            }

            // Build blocks and slots
            var blocks = new List<BlockRead>(capacity: perDb.Count * 4);
            var slots = new List<Slot>(capacity: requests.Count);

            foreach (var (db, items) in perDb)
            {
                // Sort by offset
                items.Sort((a, b) => a.offset.CompareTo(b.offset));

                // Merge ranges into blocks
                var currentStart = -1;
                var currentEnd = -1;
                var currentSlotIndices = new List<int>(capacity: 64);

                void FlushBlock()
                {
                    if (currentStart < 0) return;
                    var length = currentEnd - currentStart;

                    blocks.Add(new BlockRead
                    {
                        Db = db,
                        Start = currentStart,
                        Length = length,
                        SlotIndices = currentSlotIndices.ToArray()
                    });

                    currentStart = -1;
                    currentEnd = -1;
                    currentSlotIndices.Clear();
                }

                for (var j = 0; j < items.Count; j++)
                {
                    var it = items[j];
                    var start = it.offset;
                    var end = checked(it.offset + it.len);

                    if (currentStart < 0)
                    {
                        currentStart = start;
                        currentEnd = end;
                    }
                    else
                    {
                        // If within merge gap and not exceeding max block size, merge
                        var gap = start - currentEnd;
                        var mergedEnd = Math.Max(currentEnd, end);
                        var mergedLen = mergedEnd - currentStart;

                        var canMerge = gap <= mergeGapBytes && mergedLen <= maxBlockBytes;

                        if (!canMerge)
                        {
                            FlushBlock();
                            currentStart = start;
                            currentEnd = end;
                        }
                        else
                        {
                            currentEnd = mergedEnd;
                        }
                    }

                    // Create slot now (we will compute RelOffset after we know block start; but we have it already as currentStart)
                    // However currentStart may change only on flush/new block; for merged in same block it stays stable.
                    var slotIndex = slots.Count;
                    slots.Add(new Slot
                    {
                        RequestIndex = it.requestIndex,
                        OriginalAddress = it.addr,
                        Db = db,
                        AbsOffset = it.offset,
                        RelOffset = it.offset - currentStart,
                        ByteLength = it.len,
                        Kind = it.kind,
                        BitIndex = it.bit,
                        StringLength = it.strLen
                    });

                    currentSlotIndices.Add(slotIndex);

                    // IMPORTANT: When currentStart changes (block flush/new), relOffset for slots in new block is correct.
                    // When we flush, previous block's relOffsets are already correct.
                    // In this approach, relOffset computed using currentStart at the moment of slot creation.
                    // That is correct because currentStart never changes within the same block.
                }

                FlushBlock();

                // Fix relOffset for each slot inside each block (robustness):
                // Because we set relOffset using currentStart during creation, it's safe,
                // but we can still ensure consistency by recomputing from block start.
                // We'll do it in a second pass over blocks for this DB:
                // (To keep code simpler, we'll do global fix later.)
            }

            // Global fix: recompute rel offsets based on actual block start
            // Build map (db, start, end) -> slot indices already done; just recompute using block.Start
            // (We only need block.Start; slot.AbsOffset is stored.)
            foreach (var b in blocks)
            {
                foreach (var si in b.SlotIndices)
                {
                    var s = slots[si];
                    slots[si] = s with { RelOffset = s.AbsOffset - b.Start };
                }
            }

            // Sort blocks for stable execution order (by db then start)
            blocks.Sort((a, b) =>
            {
                var c = a.Db.CompareTo(b.Db);
                return c != 0 ? c : a.Start.CompareTo(b.Start);
            });

            return new ReadPlan(
                Blocks: blocks,
                Slots: slots.ToArray(),
                InvalidRequests: invalid.ToArray());
        }

        /// <summary>
        /// 解析 S7 地址为 DB 号、字节偏移、位索引（仅 DBX）、推断长度与类型。
        /// 支持 DBX、DBB、DBW、DBD 四种格式，返回 inferredLength 与 inferredKind。
        /// 无法解析返回 false。
        /// </summary>
        private static bool TryParseS7DbAddress(
   string address,
   out int db,
   out int byteOffset,
   out int? bitIndex,
   out int inferredLength,
   out S7ValueKind inferredKind)
        {
            db = 0;
            byteOffset = 0;
            bitIndex = null;
            inferredLength = 0;
            inferredKind = default;

            if (string.IsNullOrWhiteSpace(address))
                return false;

            var m = S7AddressPatterns.Dbx.Match(address);
            if (m.Success &&
                int.TryParse(m.Groups[1].Value, out db) &&
                int.TryParse(m.Groups[2].Value, out byteOffset) &&
                int.TryParse(m.Groups[3].Value, out var bit))
            {
                if ((uint)bit <= 7)
                {
                    bitIndex = bit;
                    inferredLength = 1;
                    inferredKind = S7ValueKind.Bool;
                    return true;
                }
                return false;
            }

            m = S7AddressPatterns.Dbb.Match(address);
            if (m.Success &&
                int.TryParse(m.Groups[1].Value, out db) &&
                int.TryParse(m.Groups[2].Value, out byteOffset))
            {
                inferredLength = 1;
                inferredKind = S7ValueKind.Byte;
                return true;
            }

            m = S7AddressPatterns.Dbw.Match(address);
            if (m.Success &&
                int.TryParse(m.Groups[1].Value, out db) &&
                int.TryParse(m.Groups[2].Value, out byteOffset))
            {
                inferredLength = 2;
                inferredKind = S7ValueKind.UInt16;
                return true;
            }

            m = S7AddressPatterns.Dbd.Match(address);
            if (m.Success &&
                int.TryParse(m.Groups[1].Value, out db) &&
                int.TryParse(m.Groups[2].Value, out byteOffset))
            {
                inferredLength = 4;
                inferredKind = S7ValueKind.Real; // default; can be overridden via DataType to Int32/UInt32 etc.
                return true;
            }

            return false;
        }

        /// <summary>
        /// 根据 DataType 字符串解析为 S7ValueKind。
        /// 支持 Bool、Byte、Word、UInt16、Int16、UInt32、Int32、Real、Float、String(16) 等。
        /// 未知或空时回退 inferred。
        /// </summary>
        private static S7ValueKind ResolveKind(string? dataType, S7ValueKind inferred)
        {
            if (string.IsNullOrWhiteSpace(dataType))
                return inferred;

            var dt = dataType.Trim();

            // Normalize common forms
            // Examples: "Bool", "BOOLEAN", "bit", "UInt16", "WORD", "Int16", "UInt32", "DWord", "Int32", "DInt", "Real", "Float", "String(16)"
            if (dt.Equals("bool", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("boolean", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("bit", StringComparison.OrdinalIgnoreCase))
                return S7ValueKind.Bool;

            if (dt.Equals("byte", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("dbb", StringComparison.OrdinalIgnoreCase))
                return S7ValueKind.Byte;

            if (dt.Equals("uint16", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("word", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("dbw", StringComparison.OrdinalIgnoreCase))
                return S7ValueKind.UInt16;

            if (dt.Equals("int16", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("short", StringComparison.OrdinalIgnoreCase))
                return S7ValueKind.Int16;

            if (dt.Equals("uint32", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("dword", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("udint", StringComparison.OrdinalIgnoreCase))
                return S7ValueKind.UInt32;

            if (dt.Equals("int32", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("dint", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("long", StringComparison.OrdinalIgnoreCase))
                return S7ValueKind.Int32;

            if (dt.Equals("real", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("float", StringComparison.OrdinalIgnoreCase) ||
                dt.Equals("single", StringComparison.OrdinalIgnoreCase))
                return S7ValueKind.Real;

            if (dt.StartsWith("string", StringComparison.OrdinalIgnoreCase))
                return S7ValueKind.String;

            // Unknown -> fallback to inferred
            return inferred;
        }

        /// <summary>
        /// 根据 S7ValueKind 确定读取字节长度。
        /// Bool=1、Byte=1、Word/Int16=2、UInt32/Int32/Real=4，String 由 ParseStringLength 决定。
        /// 返回用于 ReadBytes 的字节数。
        /// </summary>
        private static int ResolveLength(S7ValueKind kind, int inferredLen, string? dataType)
        {
            // Most kinds have fixed length; inferredLen used as fallback.
            return kind switch
            {
                S7ValueKind.Bool => 1,
                S7ValueKind.Byte => 1,
                S7ValueKind.UInt16 => 2,
                S7ValueKind.Int16 => 2,
                S7ValueKind.UInt32 => 4,
                S7ValueKind.Int32 => 4,
                S7ValueKind.Real => 4,
                S7ValueKind.String => inferredLen, // will be overwritten in build
                _ => inferredLen
            };
        }

        /// <summary>
        /// 从 DataType 如 "String(16)" 或 "String:16" 解析字符串最大长度。
        /// 用于 S7 字符串布局 [maxLen][curLen][data...] 的读取字节数计算。
        /// 无法解析返回 null。
        /// </summary>
        private static int? ParseStringLength(string? dataType)
        {
            if (string.IsNullOrWhiteSpace(dataType)) return null;
            var dt = dataType.Trim();

            // "String(16)" or "String:16" or "String16"
            var m = Regex.Match(dt, @"string\s*(?:\(|:)?\s*(\d+)\s*\)?", RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var n))
                return n;

            return null;
        }
    }

    /// <summary>
    /// S7 缓冲区解码：按 S7ValueKind 将字节解析为 .NET 类型。
    /// 使用大端序（BinaryPrimitives.ReadXxxBigEndian），Real 使用 Int32BitsToSingle。
    /// Bool 需 bitIndex，String 需 stringLength。
    /// </summary>
    internal static class S7Decoder
    {
        /// <summary>
        /// 从 span 解析指定 kind 的值。
        /// Bool 需 bitIndex；String 需 stringLength；其余类型按固定长度解析。
        /// 返回 bool、byte、ushort、short、uint、int、float、string 或 null。
        /// </summary>
        public static object? Decode(ReadOnlySpan<byte> span, S7ValueKind kind, int? bitIndex, int? stringLength)
        {
            return kind switch
            {
                S7ValueKind.Bool => DecodeBool(span, bitIndex),
                S7ValueKind.Byte => span.Length >= 1 ? span[0] : null,

                S7ValueKind.UInt16 => span.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(span) : null,
                S7ValueKind.Int16 => span.Length >= 2 ? BinaryPrimitives.ReadInt16BigEndian(span) : null,

                S7ValueKind.UInt32 => span.Length >= 4 ? BinaryPrimitives.ReadUInt32BigEndian(span) : null,
                S7ValueKind.Int32 => span.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(span) : null,

                S7ValueKind.Real => span.Length >= 4 ? BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(span)) : null,

                S7ValueKind.String => DecodeS7String(span, stringLength),

                _ => null
            };
        }

        /// <summary>
        /// 解析 Bool：从 span[0] 的指定位（bitIndex 0~7）读取。
        /// 使用 (span[0] >> bit) & 1 提取位值。
        /// span 长度不足或 bitIndex 无效返回 null。
        /// </summary>
        private static bool? DecodeBool(ReadOnlySpan<byte> span, int? bitIndex)
        {
            if (span.Length < 1) return null;
            if (bitIndex is null) return null;
            var bit = bitIndex.Value;
            if ((uint)bit > 7) return null;
            return ((span[0] >> bit) & 1) != 0;
        }

        /// <summary>
        /// 解析 S7 字符串：布局 [maxLen][curLen][data...]。
        /// span[0]=最大长度，span[1]=当前长度，后续为 ASCII 字符。
        /// strLen 为 DataType 中指定的最大长度，用于边界检查。
        /// </summary>
        private static string? DecodeS7String(ReadOnlySpan<byte> span, int? strLen)
        {
            if (strLen is null || strLen <= 0) return null;
            if (span.Length < 2) return null;

            var maxLen = span[0];
            var curLen = span[1];

            // Defensive: cap by provided length and actual buffer
            var allowed = Math.Min(strLen.Value, maxLen);
            var n = Math.Min((int)curLen, allowed);

            if (span.Length < 2 + n) return null;
            if (n <= 0) return string.Empty;

            // Siemens often uses ASCII; adjust if your PLC uses another encoding.
            return Encoding.ASCII.GetString(span.Slice(2, n));
        }
    }

    /// <summary>
    /// ReadPlan 缓存键，由 requests 的地址与 DataType 哈希而成。
    /// 顺序敏感：相同 requests 且顺序相同才命中同一 plan。
    /// 实现 IEquatable 用于 Dictionary 查找。
    /// </summary>
    internal readonly struct ReadPlanKey : IEquatable<ReadPlanKey>
    {
        private readonly int _hash;

        private ReadPlanKey(int hash) => _hash = hash;

        /// <summary>
        /// 从 requests 构建缓存键。
        /// 对每个 request 的 Address 与 DataType 做不区分大小写的哈希组合。
        /// 顺序敏感，用于 ReadPlanCache 的 key。
        /// </summary>
        public static ReadPlanKey FromRequests(IReadOnlyList<DriverReadRequest> requests)
        {
            // Order-sensitive: because results are order-sensitive.
            // We hash normalized address + datatype.
            unchecked
            {
                var h = 17;
                h = (h * 31) ^ requests.Count;

                for (var i = 0; i < requests.Count; i++)
                {
                    var addr = requests[i]?.Address;
                    var a = addr?.Address?.Trim() ?? string.Empty;
                    var dt = addr?.DataType?.Trim() ?? string.Empty;

                    h = (h * 31) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(a);
                    h = (h * 31) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(dt);
                }

                return new ReadPlanKey(h);
            }
        }

        public bool Equals(ReadPlanKey other) => _hash == other._hash;
        public override bool Equals(object? obj) => obj is ReadPlanKey k && Equals(k);
        public override int GetHashCode() => _hash;
    }

    /// <summary>
    /// ReadPlan 缓存：相同 requests 复用已构建的 plan。
    /// 使用 ReadPlanKey 作为 key，线程安全（lock 保护）。
    /// 减少重复解析与块合并的开销。
    /// </summary>
    internal sealed class ReadPlanCache
    {
        private readonly Dictionary<ReadPlanKey, ReadPlan> _cache = new();
        private readonly object _sync = new();

        /// <summary>
        /// 获取或创建 plan。若 key 已存在则返回缓存；否则调用 factory 创建并缓存。
        /// 使用 lock 保证线程安全。
        /// factory 仅在未命中时调用一次。
        /// </summary>
        public ReadPlan GetOrAdd(ReadPlanKey key, Func<ReadPlan> factory)
        {
            lock (_sync)
            {
                if (_cache.TryGetValue(key, out var plan))
                    return plan;

                plan = factory();
                _cache[key] = plan;
                return plan;
            }
        }
    }
}
