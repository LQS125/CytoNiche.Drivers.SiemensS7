#pragma once

#include <any>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <exception>
#include <functional>
#include <future>
#include <memory>
#include <mutex>
#include <optional>
#include <regex>
#include <semaphore>
#include <span>
#include <stdexcept>
#include <string>
#include <typeinfo>
#include <unordered_map>
#include <vector>

// 外部依赖 — 对应 C# 的 using 语句
// 这些类型应由对应的 C++ 平台库提供

namespace CytoNiche::Platform::Abstractions::Drivers
{
    enum class DriverErrorCode
    {
        None, Canceled, NotConnected, ConnectFailed,
        Timeout, ProtocolError, InternalError, InvalidArgument, PartialFailure
    };

    enum class DriverConnectionState
    {
        Disconnected, Connecting, Connected, Disconnecting, Faulted
    };

    struct DriverAddress
    {
        std::string Address;
        std::optional<std::string> DataType;
    };

    struct DriverReadRequest
    {
        std::optional<DriverAddress> Address;
    };

    struct DriverWriteRequest
    {
        std::optional<DriverAddress> Address;
        std::any Value;
    };

    struct DriverReadValue
    {
        DriverAddress Address;
        std::any Value;
        DriverErrorCode ErrorCode{DriverErrorCode::None};
        std::string Message;
        std::optional<std::string> VendorCode;

        DriverReadValue() = default;

        DriverReadValue(DriverAddress addr, std::any val, DriverErrorCode code,
                        std::string msg, std::optional<std::string> vendor)
            : Address(std::move(addr)), Value(std::move(val)), ErrorCode(code),
              Message(std::move(msg)), VendorCode(std::move(vendor)) {}
    };

    struct DriverConnectionStateChangedEvent
    {
        std::string DeviceId;
        DriverConnectionState NewState;
        DriverErrorCode ErrorCode;
        std::string Message;
        std::optional<std::string> VendorCode;

        DriverConnectionStateChangedEvent(std::string deviceId, DriverConnectionState newState,
                                          DriverErrorCode errorCode, std::string message,
                                          std::optional<std::string> vendorCode)
            : DeviceId(std::move(deviceId)), NewState(newState), ErrorCode(errorCode),
              Message(std::move(message)), VendorCode(std::move(vendorCode)) {}
    };

    struct DriverResult
    {
        bool IsSuccess{false};
        DriverErrorCode Code{DriverErrorCode::None};
        std::string Message;
        std::optional<std::string> VendorCode;

        static DriverResult Success()
        {
            DriverResult r;
            r.IsSuccess = true;
            return r;
        }

        static DriverResult Fail(DriverErrorCode code, std::string msg,
                                 std::optional<std::string> vendor = std::nullopt)
        {
            DriverResult r;
            r.IsSuccess = false;
            r.Code = code;
            r.Message = std::move(msg);
            r.VendorCode = std::move(vendor);
            return r;
        }
    };

    template<typename T>
    struct DriverResultT
    {
        bool IsSuccess{false};
        DriverErrorCode Code{DriverErrorCode::None};
        std::string Message;
        std::optional<std::string> VendorCode;
        std::optional<T> Value;

        static DriverResultT Success(T val)
        {
            DriverResultT r;
            r.IsSuccess = true;
            r.Value = std::move(val);
            return r;
        }

        static DriverResultT Fail(DriverErrorCode code, std::string msg,
                                  std::optional<std::string> vendor = std::nullopt)
        {
            DriverResultT r;
            r.IsSuccess = false;
            r.Code = code;
            r.Message = std::move(msg);
            r.VendorCode = std::move(vendor);
            return r;
        }
    };

    class IDriver
    {
    public:
        virtual ~IDriver() = default;
    };
}

// 对应 C# 的 using S7.Net;
namespace S7
{
    enum class CpuType { S71200, S71500, S7300, S7400 };
    enum class DataType { DataBlock, Input, Output, Memory, Timer, Counter };

    class Plc
    {
    public:
        Plc(CpuType cpuType, const std::string& ipAddress, short rack, short slot);
        void SetReadTimeout(int ms);
        void SetWriteTimeout(int ms);
        bool IsConnected() const;
        void Open(std::stop_token ct = {});
        void Close();
        std::future<std::vector<uint8_t>> ReadBytesAsync(DataType, int db, int start,
                                                          int length, std::stop_token ct = {});
        std::future<std::any> ReadAsync(const std::string& address, std::stop_token ct = {});
        std::future<void> WriteAsync(const std::string& address, const std::any& value,
                                     std::stop_token ct = {});
    };
}

// 对应 C# 的 using Microsoft.Extensions.Logging;
namespace Microsoft::Extensions::Logging
{
    template<typename T>
    class ILogger
    {
    public:
        virtual ~ILogger() = default;
        virtual void LogWarning(const std::string& message) = 0;
    };
}

// 对应 C# 的 System.OperationCanceledException
class OperationCanceledException : public std::runtime_error
{
public:
    using std::runtime_error::runtime_error;
};

namespace CytoNiche::Drivers::SiemensS7
{
    using namespace CytoNiche::Platform::Abstractions::Drivers;
    using Microsoft::Extensions::Logging::ILogger;

    // =========================================================================
    // 以下为 SiemensS7Driver.cs 内部定义的类型
    // =========================================================================

    /// <summary>
    /// S7 值类型，用于解析 ReadBytes 返回的缓冲区。
    /// 覆盖 Bool、Byte、UInt16、Int16、UInt32、Int32、Real、String。
    /// 与 DriverAddress.DataType 和 ResolveKind 配合使用。
    /// </summary>
    enum class S7ValueKind
    {
        Bool,
        Byte,
        UInt16,
        Int16,
        UInt32,
        Int32,
        Real,
        String
    };

    struct ReadPlan;
    struct BlockRead;
    struct Slot;
    struct InvalidRequest;

    /// <summary>
    /// S7 地址解析正则，统一复用避免重复定义。
    /// 包含 Dbx（DBXy.z）、Dbb（DBBy）、Dbw（DBWy）、Dbd（DBDy）。
    /// ReadPlanBuilder 与 ReadValueWithTypeDetectionAsync 均使用此类。
    /// </summary>
    struct S7AddressPatterns
    {
        static const std::regex& Dbx()
        {
            static const std::regex re(
                R"(^\s*DB\s*(\d+)\s*\.\s*DBX\s*(\d+)\s*\.\s*(\d+)\s*$)",
                std::regex::icase | std::regex::optimize);
            return re;
        }

        static const std::regex& Dbb()
        {
            static const std::regex re(
                R"(^\s*DB\s*(\d+)\s*\.\s*DBB\s*(\d+)\s*$)",
                std::regex::icase | std::regex::optimize);
            return re;
        }

        static const std::regex& Dbw()
        {
            static const std::regex re(
                R"(^\s*DB\s*(\d+)\s*\.\s*DBW\s*(\d+)\s*$)",
                std::regex::icase | std::regex::optimize);
            return re;
        }

        static const std::regex& Dbd()
        {
            static const std::regex re(
                R"(^\s*DB\s*(\d+)\s*\.\s*DBD\s*(\d+)\s*$)",
                std::regex::icase | std::regex::optimize);
            return re;
        }
    };

    /// <summary>
    /// 一次 ReadBytes 调用所对应的块。
    /// 包含 DB 号、起始字节偏移、读取长度、以及属于该块的 Slot 索引数组。
    /// 执行时对每个 Block 调用 ReadBytesAsync(db, start, length)，再从缓冲区解码各 Slot。
    /// </summary>
    struct BlockRead
    {
        int Db{0};
        int Start{0};
        int Length{0};
        std::vector<int> SlotIndices;
    };

    /// <summary>
    /// 无法解析或无效的读请求。
    /// 由 ReadPlanBuilder 在构建时记录，包含 RequestIndex、OriginalAddress、ErrorCode、Message。
    /// 最终会填入 results 对应位置，表示该点读取失败。
    /// </summary>
    struct InvalidRequest
    {
        int RequestIndex{0};
        DriverAddress OriginalAddress;
        DriverErrorCode ErrorCode{DriverErrorCode::None};
        std::string Message;
        std::optional<std::string> VendorCode;
    };

    /// <summary>
    /// 读计划中的单点：对应一个 requests 中的请求。
    /// 包含 RequestIndex、原始地址、DB/绝对偏移/相对偏移/字节长度、Kind、BitIndex、StringLength。
    /// 解码时根据 RelOffset 和 ByteLength 从块缓冲区切片，再用 S7Decoder 解析。
    /// </summary>
    struct Slot
    {
        int RequestIndex{0};
        DriverAddress OriginalAddress;

        int Db{0};
        int AbsOffset{0};

        int RelOffset{0};
        int ByteLength{0};

        S7ValueKind Kind{S7ValueKind::Byte};
        std::optional<int> BitIndex;
        std::optional<int> StringLength;
    };

    /// <summary>
    /// 批量读取计划：描述如何将 requests 映射为块读取与解码。
    /// 包含 Blocks（需执行的 ReadBytes 块）、Slots（每点与块内偏移的映射）、InvalidRequests。
    /// 由 ReadPlanBuilder.Build 生成，可被 ReadPlanCache 缓存。
    /// </summary>
    struct ReadPlan
    {
        std::vector<BlockRead> Blocks;
        std::vector<Slot> Slots;
        std::vector<InvalidRequest> InvalidRequests;
    };

    /// <summary>
    /// ReadPlan 缓存键，由 requests 的地址与 DataType 哈希而成。
    /// 顺序敏感：相同 requests 且顺序相同才命中同一 plan。
    /// 实现 IEquatable 用于 Dictionary 查找。
    /// </summary>
    struct ReadPlanKey
    {
        const int Hash;

        explicit ReadPlanKey(int hash) : Hash(hash) {}

        bool operator==(const ReadPlanKey& other) const { return Hash == other.Hash; }
        bool operator!=(const ReadPlanKey& other) const { return Hash != other.Hash; }
    };
}

template<>
struct std::hash<CytoNiche::Drivers::SiemensS7::ReadPlanKey>
{
    size_t operator()(const CytoNiche::Drivers::SiemensS7::ReadPlanKey& key) const noexcept
    {
        return static_cast<size_t>(key.Hash);
    }
};

namespace CytoNiche::Drivers::SiemensS7
{
    /// <summary>
    /// S7 缓冲区解码：按 S7ValueKind 将字节解析为 .NET 类型。
    /// 使用大端序（BinaryPrimitives.ReadXxxBigEndian），Real 使用 Int32BitsToSingle。
    /// Bool 需 bitIndex，String 需 stringLength。
    /// </summary>
    struct S7Decoder
    {
        /// <summary>
        /// 从 span 解析指定 kind 的值。
        /// Bool 需 bitIndex；String 需 stringLength；其余类型按固定长度解析。
        /// 返回 bool、byte、ushort、short、uint、int、float、string 或 null。
        /// </summary>
        static std::any Decode(std::span<const uint8_t> span, S7ValueKind kind,
                               std::optional<int> bitIndex, std::optional<int> stringLength)
        {
            switch (kind)
            {
                case S7ValueKind::Bool:   return DecodeBool(span, bitIndex);
                case S7ValueKind::Byte:   return span.size() >= 1 ? std::any(span[0]) : std::any();
                case S7ValueKind::UInt16: return ReadUInt16(span);
                case S7ValueKind::Int16:  return ReadInt16(span);
                case S7ValueKind::UInt32: return ReadUInt32(span);
                case S7ValueKind::Int32:  return ReadInt32(span);
                case S7ValueKind::Real:   return ReadReal(span);
                case S7ValueKind::String: return DecodeS7String(span, stringLength);
                default:                  return std::any();
            }
        }

    private:
        static std::any DecodeBool(std::span<const uint8_t> span, std::optional<int> bitIndex)
        {
            if (span.size() < 1 || !bitIndex.has_value()) return std::any();
            int bit = bitIndex.value();
            if (static_cast<unsigned>(bit) > 7) return std::any();
            return std::any(static_cast<bool>((span[0] >> bit) & 1));
        }

        static std::any ReadUInt16(std::span<const uint8_t> span)
        {
            if (span.size() < 2) return std::any();
            uint16_t v = (static_cast<uint16_t>(span[0]) << 8) | static_cast<uint16_t>(span[1]);
            return std::any(v);
        }

        static std::any ReadInt16(std::span<const uint8_t> span)
        {
            if (span.size() < 2) return std::any();
            int16_t v = static_cast<int16_t>(
                (static_cast<uint16_t>(span[0]) << 8) | static_cast<uint16_t>(span[1]));
            return std::any(v);
        }

        static std::any ReadUInt32(std::span<const uint8_t> span)
        {
            if (span.size() < 4) return std::any();
            uint32_t v = (static_cast<uint32_t>(span[0]) << 24) |
                         (static_cast<uint32_t>(span[1]) << 16) |
                         (static_cast<uint32_t>(span[2]) <<  8) |
                          static_cast<uint32_t>(span[3]);
            return std::any(v);
        }

        static std::any ReadInt32(std::span<const uint8_t> span)
        {
            if (span.size() < 4) return std::any();
            int32_t v = (static_cast<uint32_t>(span[0]) << 24) |
                        (static_cast<uint32_t>(span[1]) << 16) |
                        (static_cast<uint32_t>(span[2]) <<  8) |
                         static_cast<uint32_t>(span[3]);
            return std::any(v);
        }

        static std::any ReadReal(std::span<const uint8_t> span)
        {
            if (span.size() < 4) return std::any();
            uint32_t bits = (static_cast<uint32_t>(span[0]) << 24) |
                            (static_cast<uint32_t>(span[1]) << 16) |
                            (static_cast<uint32_t>(span[2]) <<  8) |
                             static_cast<uint32_t>(span[3]);
            float result;
            std::memcpy(&result, &bits, sizeof(result));
            return std::any(result);
        }

        static std::any DecodeS7String(std::span<const uint8_t> span, std::optional<int> strLen)
        {
            if (!strLen.has_value() || strLen.value() <= 0 || span.size() < 2)
                return std::any();

            uint8_t maxLen = span[0];
            uint8_t curLen = span[1];

            int allowed = (std::min)(strLen.value(), static_cast<int>(maxLen));
            int n = (std::min)(static_cast<int>(curLen), allowed);

            if (span.size() < static_cast<size_t>(2 + n)) return std::any();
            if (n <= 0) return std::any(std::string());

            return std::any(
                std::string(reinterpret_cast<const char*>(span.data() + 2), static_cast<size_t>(n)));
        }
    };

    /// <summary>
    /// ReadPlan 缓存键工厂方法
    /// </summary>
    inline ReadPlanKey MakeReadPlanKey(const std::vector<DriverReadRequest>& requests)
    {
        int h = 17;
        h = (h * 31) ^ static_cast<int>(requests.size());

        auto ciHash = [](const std::string& s) -> int
        {
            int result = 0;
            for (char c : s)
                result = result * 31 + static_cast<int>(std::tolower(static_cast<unsigned char>(c)));
            return result;
        };

        auto trimmed = [](const std::string& s) -> std::string
        {
            size_t first = s.find_first_not_of(" \t\r\n");
            if (first == std::string::npos) return {};
            size_t last = s.find_last_not_of(" \t\r\n");
            return s.substr(first, last - first + 1);
        };

        for (size_t i = 0; i < requests.size(); ++i)
        {
            const auto& req = requests[i];
            std::string a, dt;
            if (req.Address.has_value())
            {
                a = trimmed(req.Address->Address);
                dt = req.Address->DataType.has_value()
                    ? trimmed(req.Address->DataType.value()) : std::string();
            }
            h = (h * 31) ^ ciHash(a);
            h = (h * 31) ^ ciHash(dt);
        }

        return ReadPlanKey(h);
    }

    /// <summary>
    /// ReadPlan 缓存：相同 requests 复用已构建的 plan。
    /// 使用 ReadPlanKey 作为 key，线程安全（mutex 保护）。
    /// 减少重复解析与块合并的开销。
    /// </summary>
    class ReadPlanCache
    {
    public:
        ReadPlan GetOrAdd(const ReadPlanKey& key, const std::function<ReadPlan()>& factory)
        {
            std::lock_guard<std::mutex> lock(sync_);
            auto it = cache_.find(key);
            if (it != cache_.end()) return it->second;
            auto plan = factory();
            cache_[key] = plan;
            return plan;
        }

    private:
        std::unordered_map<ReadPlanKey, ReadPlan> cache_;
        std::mutex sync_;
    };

    /// <summary>
    /// 根据读请求构建 ReadPlan。
    /// 解析地址、按 DB 分组、按 mergeGapBytes 合并相邻块，单块不超过 maxBlockBytes。
    /// 支持 Bool、Byte、Word、Int16、Real、String 等类型。
    /// </summary>
    struct ReadPlanBuilder
    {
        /// <summary>
        /// 构建 ReadPlan。解析所有 requests，按 DB 分组。
        /// 相邻块若间隙不超过 mergeGapBytes 且合并后不超过 maxBlockBytes 则合并。
        /// 返回 Blocks、Slots、InvalidRequests。
        /// </summary>
        static ReadPlan Build(const std::vector<DriverReadRequest>& requests,
                              int maxBlockBytes, int mergeGapBytes)
        {
            if (maxBlockBytes <= 0) throw std::invalid_argument("maxBlockBytes must be > 0");
            if (mergeGapBytes < 0) mergeGapBytes = 0;

            std::unordered_map<int, std::vector<SlotEntry>> perDb;
            std::vector<InvalidRequest> invalid;

            for (int i = 0; i < static_cast<int>(requests.size()); ++i)
            {
                const auto& req = requests[i];

                if (!req.Address.has_value() || req.Address->Address.empty())
                {
                    DriverAddress emptyAddr;
                    emptyAddr.Address = "";
                    invalid.push_back({
                        i, req.Address.has_value() ? req.Address.value() : emptyAddr,
                        DriverErrorCode::InvalidArgument, "Invalid address.", std::nullopt
                    });
                    continue;
                }

                const auto& addr = req.Address.value();
                int db, byteOffset;
                std::optional<int> bitIndex;
                int inferredLen;
                S7ValueKind inferredKind;

                if (!TryParseS7DbAddress(addr.Address, db, byteOffset, bitIndex,
                                         inferredLen, inferredKind))
                {
                    invalid.push_back({
                        i, addr, DriverErrorCode::InvalidArgument,
                        "Unsupported/invalid S7 address: '" + addr.Address + "'.", "ParseFailed"
                    });
                    continue;
                }

                auto kind = ResolveKind(addr.DataType, inferredKind);
                int len = ResolveLength(kind, inferredLen, addr.DataType);

                if (kind == S7ValueKind::Bool)
                {
                    if (!bitIndex.has_value())
                    {
                        invalid.push_back({
                            i, addr, DriverErrorCode::InvalidArgument,
                            "Bool requires DBX with bit index: '" + addr.Address + "'.",
                            "MissingBitIndex"
                        });
                        continue;
                    }
                    len = 1;
                }

                std::optional<int> strLen;
                if (kind == S7ValueKind::String)
                {
                    strLen = ParseStringLength(addr.DataType);
                    if (!strLen.has_value() || strLen.value() <= 0)
                    {
                        invalid.push_back({
                            i, addr, DriverErrorCode::InvalidArgument,
                            "String requires length in DataType, e.g. 'String(16)'. "
                            "Address='" + addr.Address + "'.", "MissingStringLength"
                        });
                        continue;
                    }
                    len = 2 + strLen.value();
                }

                perDb[db].push_back({i, addr, byteOffset, len, kind, bitIndex, strLen});
            }

            std::vector<BlockRead> blocks;
            std::vector<Slot> slots;

            for (auto& [db, items] : perDb)
            {
                std::sort(items.begin(), items.end(),
                    [](const SlotEntry& a, const SlotEntry& b) { return a.Offset < b.Offset; });

                int currentStart = -1;
                int currentEnd = -1;
                std::vector<int> currentSlotIndices;

                auto flushBlock = [&]()
                {
                    if (currentStart < 0) return;
                    BlockRead br;
                    br.Db = db;
                    br.Start = currentStart;
                    br.Length = currentEnd - currentStart;
                    br.SlotIndices = currentSlotIndices;
                    blocks.push_back(std::move(br));
                    currentStart = -1;
                    currentEnd = -1;
                    currentSlotIndices.clear();
                };

                for (size_t j = 0; j < items.size(); ++j)
                {
                    const auto& it = items[j];
                    int start = it.Offset;
                    int end = start + it.Length;

                    if (currentStart < 0)
                    {
                        currentStart = start;
                        currentEnd = end;
                    }
                    else
                    {
                        int gap = start - currentEnd;
                        int mergedEnd = (std::max)(currentEnd, end);
                        int mergedLen = mergedEnd - currentStart;
                        bool canMerge = gap <= mergeGapBytes && mergedLen <= maxBlockBytes;

                        if (!canMerge)
                        {
                            flushBlock();
                            currentStart = start;
                            currentEnd = end;
                        }
                        else
                        {
                            currentEnd = mergedEnd;
                        }
                    }

                    int slotIndex = static_cast<int>(slots.size());
                    Slot slot;
                    slot.RequestIndex = it.RequestIndex;
                    slot.OriginalAddress = it.Addr;
                    slot.Db = db;
                    slot.AbsOffset = it.Offset;
                    slot.RelOffset = it.Offset - currentStart;
                    slot.ByteLength = it.Length;
                    slot.Kind = it.Kind;
                    slot.BitIndex = it.BitIndex;
                    slot.StringLength = it.StringLength;
                    slots.push_back(std::move(slot));
                    currentSlotIndices.push_back(slotIndex);
                }

                flushBlock();
            }

            for (auto& b : blocks)
                for (int si : b.SlotIndices)
                    slots[si].RelOffset = slots[si].AbsOffset - b.Start;

            std::sort(blocks.begin(), blocks.end(),
                [](const BlockRead& a, const BlockRead& b)
                {
                    int c = a.Db - b.Db;
                    return c != 0 ? c < 0 : a.Start < b.Start;
                });

            ReadPlan plan;
            plan.Blocks = std::move(blocks);
            plan.Slots = std::move(slots);
            plan.InvalidRequests = std::move(invalid);
            return plan;
        }

    private:
        struct SlotEntry
        {
            int RequestIndex;
            DriverAddress Addr;
            int Offset;
            int Length;
            S7ValueKind Kind;
            std::optional<int> BitIndex;
            std::optional<int> StringLength;
        };

        static bool TryParseS7DbAddress(const std::string& address, int& db, int& byteOffset,
                                        std::optional<int>& bitIndex, int& inferredLength,
                                        S7ValueKind& inferredKind)
        {
            db = 0; byteOffset = 0; bitIndex = std::nullopt;
            inferredLength = 0; inferredKind = S7ValueKind::Byte;
            if (address.empty()) return false;

            std::smatch m;

            if (std::regex_match(address, m, S7AddressPatterns::Dbx()) && m.size() >= 4)
            {
                try {
                    db = std::stoi(m[1].str()); byteOffset = std::stoi(m[2].str());
                    int bit = std::stoi(m[3].str());
                    if (static_cast<unsigned>(bit) <= 7)
                    { bitIndex = bit; inferredLength = 1; inferredKind = S7ValueKind::Bool; return true; }
                } catch (...) {}
                return false;
            }

            if (std::regex_match(address, m, S7AddressPatterns::Dbb()) && m.size() >= 3)
            {
                try {
                    db = std::stoi(m[1].str()); byteOffset = std::stoi(m[2].str());
                    inferredLength = 1; inferredKind = S7ValueKind::Byte; return true;
                } catch (...) {}
                return false;
            }

            if (std::regex_match(address, m, S7AddressPatterns::Dbw()) && m.size() >= 3)
            {
                try {
                    db = std::stoi(m[1].str()); byteOffset = std::stoi(m[2].str());
                    inferredLength = 2; inferredKind = S7ValueKind::UInt16; return true;
                } catch (...) {}
                return false;
            }

            if (std::regex_match(address, m, S7AddressPatterns::Dbd()) && m.size() >= 3)
            {
                try {
                    db = std::stoi(m[1].str()); byteOffset = std::stoi(m[2].str());
                    inferredLength = 4; inferredKind = S7ValueKind::Real; return true;
                } catch (...) {}
                return false;
            }

            return false;
        }

        static S7ValueKind ResolveKind(const std::optional<std::string>& dataType,
                                       S7ValueKind inferred)
        {
            if (!dataType.has_value() || dataType->empty()) return inferred;

            auto dt = *dataType;
            size_t first = dt.find_first_not_of(" \t\r\n");
            if (first == std::string::npos) return inferred;
            size_t last = dt.find_last_not_of(" \t\r\n");
            dt = dt.substr(first, last - first + 1);

            auto ieq = [](const std::string& a, const char* b) -> bool
            {
                size_t i = 0;
                for (; i < a.size() && b[i] != '\0'; ++i)
                    if (std::tolower(static_cast<unsigned char>(a[i])) !=
                        std::tolower(static_cast<unsigned char>(b[i]))) return false;
                return i == a.size() && b[i] == '\0';
            };

            if (ieq(dt, "bool") || ieq(dt, "boolean") || ieq(dt, "bit")) return S7ValueKind::Bool;
            if (ieq(dt, "byte") || ieq(dt, "dbb")) return S7ValueKind::Byte;
            if (ieq(dt, "uint16") || ieq(dt, "word") || ieq(dt, "dbw")) return S7ValueKind::UInt16;
            if (ieq(dt, "int16") || ieq(dt, "short")) return S7ValueKind::Int16;
            if (ieq(dt, "uint32") || ieq(dt, "dword") || ieq(dt, "udint")) return S7ValueKind::UInt32;
            if (ieq(dt, "int32") || ieq(dt, "dint") || ieq(dt, "long")) return S7ValueKind::Int32;
            if (ieq(dt, "real") || ieq(dt, "float") || ieq(dt, "single")) return S7ValueKind::Real;

            if (dt.size() >= 6)
            {
                std::string prefix;
                for (int i = 0; i < 6; ++i)
                    prefix += static_cast<char>(std::tolower(static_cast<unsigned char>(dt[i])));
                if (prefix == "string") return S7ValueKind::String;
            }

            return inferred;
        }

        static int ResolveLength(S7ValueKind kind, int inferredLen,
                                 const std::optional<std::string>& dataType)
        {
            switch (kind)
            {
                case S7ValueKind::Bool:   return 1;
                case S7ValueKind::Byte:   return 1;
                case S7ValueKind::UInt16: return 2;
                case S7ValueKind::Int16:  return 2;
                case S7ValueKind::UInt32: return 4;
                case S7ValueKind::Int32:  return 4;
                case S7ValueKind::Real:   return 4;
                case S7ValueKind::String: return inferredLen;
                default:                  return inferredLen;
            }
        }

        static std::optional<int> ParseStringLength(const std::optional<std::string>& dataType)
        {
            if (!dataType.has_value()) return std::nullopt;
            std::regex pattern(R"(string\s*(?:\(|:)?\s*(\d+)\s*\)?)", std::regex::icase);
            std::smatch m;
            if (std::regex_search(*dataType, m, pattern) && m.size() >= 2)
            {
                try { return std::stoi(m[1].str()); } catch (...) {}
            }
            return std::nullopt;
        }
    };

    // =========================================================================
    // SiemensS7Driver 主类
    // =========================================================================

    /// <summary>
    /// 基于 S7.Net 的 Siemens S7 驱动实现。
    ///
    /// 关键设计：
    /// 1) 单实例串行化：同一 driver 内所有 Connect/Disconnect/Read/Write 串行执行
    /// 2) 显式连接：Read/Write 不做隐式 Connect；未连接直接返回 NotConnected
    /// 3) 状态收敛：发现 _plc.IsConnected=false 会主动把 _state 收敛到 Disconnected 并发事件
    /// 4) 事件出锁：ConnectionStateChanged 一律在释放 gate 之后触发，避免死锁/阻塞驱动
    /// 5) 批量对齐：ReadMany 始终等长返回并保持顺序；允许部分点失败但整体 Success
    /// 6) 取消语义正确：ct 用于等待 gate 与底层 async IO；取消不会被"吞掉"成点位错误
    /// </summary>
    class SiemensS7Driver
    {
    public:
        static constexpr const char* DriverTypeConst = "SiemensS7";

        /// <summary>
        /// 构造 S7 驱动实例。
        /// 使用 settings 中的 CpuType、IpAddress、Rack、Slot 创建 Plc 实例。
        /// IpAddress 必填，否则抛出 ArgumentException。
        /// </summary>
        SiemensS7Driver(const std::string& deviceId,
                        const SiemensS7DriverSettings& settings,
                        std::shared_ptr<ILogger<SiemensS7Driver>> logger)
            : deviceId_(deviceId), settings_(settings), logger_(std::move(logger))
        {
            if (settings_.IpAddress.empty())
                throw std::invalid_argument("IpAddress is null/empty.");

            plc_ = std::make_unique<S7::Plc>(
                settings_.CpuType_, settings_.IpAddress,
                settings_.Rack, settings_.Slot);

            plc_->SetReadTimeout(settings_.ReadTimeoutMs);
            plc_->SetWriteTimeout(settings_.WriteTimeoutMs);
        }

        ~SiemensS7Driver()
        {
            if (disposed_.exchange(1) == 1) return;
            if (plc_ && plc_->IsConnected()) plc_->Close();
        }

        SiemensS7Driver(const SiemensS7Driver&) = delete;
        SiemensS7Driver& operator=(const SiemensS7Driver&) = delete;
        SiemensS7Driver(SiemensS7Driver&&) = delete;
        SiemensS7Driver& operator=(SiemensS7Driver&&) = delete;

        // =========================
        // 属性
        // =========================

        const std::string& GetDeviceId() const { return deviceId_; }

        const std::string& GetDriverType() const
        {
            static const std::string typeStr = "SiemensS7";
            return typeStr;
        }

        DriverConnectionState GetConnectionState() const
        {
            return state_.load(std::memory_order_acquire);
        }

        // 返回一个值元组，而不是直接返回 LastErrorSnapshot 对象
        struct LastErrorTuple
        {
            DriverErrorCode Code;
            std::string Message;
            std::optional<std::string> VendorCode;
        };

        LastErrorTuple GetLastError() const
        {
            std::lock_guard<std::mutex> lock(lastErrorMutex_);
            return {lastError_.Code, lastError_.Message, lastError_.VendorCode};
        }

        // =========================
        // 事件
        // =========================
        std::function<void(const DriverConnectionStateChangedEvent&)> ConnectionStateChanged;

        // =========================
        // 公共异步方法
        // =========================

        /// <summary>
        /// 建立与 PLC 的 TCP 连接。
        /// 若已处于 Connected 且 _plc.IsConnected 为 true，直接返回成功。
        /// 连接成功后触发 ConnectionStateChanged(Connected) 事件。
        /// </summary>
        std::future<DriverResult> ConnectAsync(std::stop_token ct = {})
        {
            return std::async(std::launch::async, [this, ct]() -> DriverResult
            {
                ThrowIfDisposed();

                auto eventsToRaise = std::vector<DriverConnectionStateChangedEvent>();
                bool acquired = false;

                try
                {
                    gate_.acquire();
                    acquired = true;

                    if (state_.load(std::memory_order_acquire) == DriverConnectionState::Connected
                        && plc_->IsConnected())
                    {
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Success();
                    }

                    EnqueueState(eventsToRaise, DriverConnectionState::Connecting,
                                 DriverErrorCode::None, "Connecting...");

                    try
                    {
                        plc_->Open(ct);

                        if (plc_->IsConnected())
                        {
                            SetLastError(DriverErrorCode::None, "", std::nullopt);
                            EnqueueState(eventsToRaise, DriverConnectionState::Connected,
                                         DriverErrorCode::None, "Connected");
                            gate_.release();
                            RaiseEvents(eventsToRaise);
                            return DriverResult::Success();
                        }

                        const std::string msg = "PLC connection failed (OpenAsync returned but IsConnected=false).";
                        SetLastError(DriverErrorCode::ConnectFailed, msg, "IsConnected=false");
                        EnqueueState(eventsToRaise, DriverConnectionState::Faulted,
                                     DriverErrorCode::ConnectFailed, msg, "IsConnected=false");
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Fail(DriverErrorCode::ConnectFailed, msg, "IsConnected=false");
                    }
                    catch (const OperationCanceledException&)
                    {
                        if (plc_->IsConnected())
                        {
                            SetLastError(DriverErrorCode::None, "", std::nullopt);
                            EnqueueState(eventsToRaise, DriverConnectionState::Connected,
                                         DriverErrorCode::None,
                                         "Connect completed (cancellation observed after completion).");
                            gate_.release();
                            RaiseEvents(eventsToRaise);
                            return DriverResult::Success();
                        }

                        SetLastError(DriverErrorCode::Canceled, "Connect canceled.", std::nullopt);
                        EnqueueState(eventsToRaise, DriverConnectionState::Disconnected,
                                     DriverErrorCode::Canceled, "Connect canceled.");
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Fail(DriverErrorCode::Canceled, "Connect canceled.");
                    }
                    catch (const std::exception& ex)
                    {
                        auto [code, message, vendor] = MapException(ex, "Connect");

                        SetLastError(code, message, vendor);
                        EnqueueState(eventsToRaise, DriverConnectionState::Faulted, code, message, vendor);

                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Fail(code, message, vendor);
                    }
                }
                catch (const OperationCanceledException&)
                {
                    SetLastError(DriverErrorCode::Canceled, "Connect canceled.", std::nullopt);
                    if (acquired) gate_.release();
                    RaiseEvents(eventsToRaise);
                    return DriverResult::Fail(DriverErrorCode::Canceled, "Connect canceled.");
                }
            });
        }

        /// <summary>
        /// 关闭与 PLC 的 TCP 连接。
        /// 若已处于 Disconnected 且 _plc.IsConnected 为 false，直接返回成功。
        /// 断开成功后触发 ConnectionStateChanged(Disconnected) 事件。
        /// </summary>
        std::future<DriverResult> DisconnectAsync(std::stop_token ct = {})
        {
            return std::async(std::launch::async, [this, ct]() -> DriverResult
            {
                ThrowIfDisposed();

                auto eventsToRaise = std::vector<DriverConnectionStateChangedEvent>();
                bool acquired = false;

                try
                {
                    gate_.acquire();
                    acquired = true;

                    if (state_.load(std::memory_order_acquire) == DriverConnectionState::Disconnected
                        && !plc_->IsConnected())
                    {
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Success();
                    }

                    EnqueueState(eventsToRaise, DriverConnectionState::Disconnecting,
                                 DriverErrorCode::None, "Disconnecting...");

                    try
                    {
                        plc_->Close();

                        SetLastError(DriverErrorCode::None, "", std::nullopt);
                        EnqueueState(eventsToRaise, DriverConnectionState::Disconnected,
                                     DriverErrorCode::None, "Disconnected");
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Success();
                    }
                    catch (const std::exception& ex)
                    {
                        auto [code, message, vendor] = MapException(ex, "Disconnect");

                        SetLastError(code, message, vendor);
                        EnqueueState(eventsToRaise, DriverConnectionState::Faulted, code, message, vendor);
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Fail(code, message, vendor);
                    }
                }
                catch (const OperationCanceledException&)
                {
                    SetLastError(DriverErrorCode::Canceled, "Disconnect canceled.", std::nullopt);
                    if (acquired) gate_.release();
                    RaiseEvents(eventsToRaise);
                    return DriverResult::Fail(DriverErrorCode::Canceled, "Disconnect canceled.");
                }
            });
        }

        /// <summary>
        /// 单点读取指定地址的值。
        /// 对 DBD 格式使用 ReadBytesAsync 优化；其余格式走 S7.Net ReadAsync。
        /// 需先 Connect，否则返回 NotConnected。
        /// </summary>
        std::future<DriverResultT<DriverReadValue>> ReadAsync(
            const DriverReadRequest& request, std::stop_token ct = {})
        {
            return std::async(std::launch::async, [this, request, ct]() -> DriverResultT<DriverReadValue>
            {
                ThrowIfDisposed();

                if (!request.Address.has_value() || request.Address->Address.empty())
                    return DriverResultT<DriverReadValue>::Fail(
                        DriverErrorCode::InvalidArgument, "address is null/empty.");

                auto eventsToRaise = std::vector<DriverConnectionStateChangedEvent>();
                bool acquired = false;

                try
                {
                    gate_.acquire();
                    acquired = true;

                    if (!EnsureConnectedAndConvergeStateIfNeeded(eventsToRaise))
                    {
                        SetLastError(DriverErrorCode::NotConnected, "Driver is not connected.", std::nullopt);
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResultT<DriverReadValue>::Fail(
                            DriverErrorCode::NotConnected, "Driver is not connected.");
                    }

                    try
                    {
                        auto value = ReadValueWithTypeDetectionAsync(request.Address.value(), ct);

                        DriverReadValue rv(request.Address.value(), value,
                                           DriverErrorCode::None, "", std::nullopt);

                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResultT<DriverReadValue>::Success(std::move(rv));
                    }
                    catch (const OperationCanceledException&)
                    {
                        SetLastError(DriverErrorCode::Canceled, "Read canceled.", std::nullopt);
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResultT<DriverReadValue>::Fail(
                            DriverErrorCode::Canceled, "Read canceled.");
                    }
                    catch (const std::exception& ex)
                    {
                        auto addr = request.Address.has_value() ? request.Address->Address : std::string();
                        auto [code, message, vendor] = MapException(ex, "Read(" + addr + ")");

                        SetLastError(code, message, vendor);

                        if (IsConnectionClass(code))
                            EnqueueState(eventsToRaise, DriverConnectionState::Disconnected,
                                         code, message, vendor);

                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResultT<DriverReadValue>::Fail(code, message, vendor);
                    }
                }
                catch (const OperationCanceledException&)
                {
                    SetLastError(DriverErrorCode::Canceled, "Read canceled.", std::nullopt);
                    if (acquired) gate_.release();
                    RaiseEvents(eventsToRaise);
                    return DriverResultT<DriverReadValue>::Fail(
                        DriverErrorCode::Canceled, "Read canceled.");
                }
            });
        }

        /// <summary>
        /// 批量读取多个点位，返回与 requests 等长且顺序一致的结果数组。
        /// 按 ReadPlan 分组后逐块 ReadBytesAsync，再用 S7Decoder 解码到各 slot。
        /// 部分点位失败时仍返回 Success，失败点位的 DriverReadValue 带错误码。
        /// </summary>
        std::future<DriverResultT<std::vector<DriverReadValue>>> ReadManyAsync(
            const std::vector<DriverReadRequest>& requests, std::stop_token ct = {})
        {
            return std::async(std::launch::async,
                [this, requests, ct]() -> DriverResultT<std::vector<DriverReadValue>>
            {
                ThrowIfDisposed();

                if (requests.empty())
                    return DriverResultT<std::vector<DriverReadValue>>::Success({});

                auto eventsToRaise = std::vector<DriverConnectionStateChangedEvent>();
                bool acquired = false;

                try
                {
                    gate_.acquire();
                    acquired = true;

                    if (!EnsureConnectedAndConvergeStateIfNeeded(eventsToRaise))
                    {
                        SetLastError(DriverErrorCode::NotConnected, "Driver is not connected.", std::nullopt);
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResultT<std::vector<DriverReadValue>>::Fail(
                            DriverErrorCode::NotConnected, "Driver is not connected.");
                    }

                    auto results = std::vector<DriverReadValue>(requests.size());

                    ReadPlan plan;
                    try
                    {
                        auto planKey = MakeReadPlanKey(requests);
                        plan = readPlanCache_.GetOrAdd(planKey, [&]()
                        {
                            return ReadPlanBuilder::Build(
                                requests, GetMaxBlockBytes(), GetMergeGapBytes());
                        });
                    }
                    catch (const std::exception& ex)
                    {
                        auto msg = std::string("ReadMany: BuildReadPlan failed. ") + ex.what();
                        SetLastError(DriverErrorCode::InvalidArgument, msg, typeid(ex).name());

                        for (size_t i = 0; i < requests.size(); ++i)
                        {
                            auto addr = requests[i].Address.has_value()
                                ? requests[i].Address.value() : DriverAddress{};
                            results[i] = DriverReadValue(addr, std::any(),
                                DriverErrorCode::InvalidArgument, msg, typeid(ex).name());
                        }

                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResultT<std::vector<DriverReadValue>>::Success(std::move(results));
                    }

                    bool disconnected = false;
                    std::string disconnectMsg = "Disconnected.";

                    for (const auto& block : plan.Blocks)
                    {
                        if (disconnected) break;
                        if (ct.stop_requested())
                            throw OperationCanceledException("ReadMany canceled.");

                        std::vector<uint8_t> bytes;
                        try
                        {
                            auto fut = plc_->ReadBytesAsync(
                                S7::DataType::DataBlock, block.Db, block.Start, block.Length, ct);
                            bytes = fut.get();

                            if (bytes.size() < static_cast<size_t>(block.Length))
                            {
                                for (int slotIndex : block.SlotIndices)
                                {
                                    const auto& slot = plan.Slots[slotIndex];
                                    results[slot.RequestIndex] = DriverReadValue(
                                        slot.OriginalAddress, std::any(),
                                        DriverErrorCode::ProtocolError,
                                        "ReadBytes returned insufficient data.", "InsufficientBytes");
                                }
                                continue;
                            }

                            auto dataSpan = std::span<const uint8_t>(bytes.data(), block.Length);

                            for (int slotIndex : block.SlotIndices)
                            {
                                const auto& slot = plan.Slots[slotIndex];

                                try
                                {
                                    if (slot.RelOffset < 0 ||
                                        static_cast<size_t>(slot.RelOffset + slot.ByteLength) > dataSpan.size())
                                    {
                                        results[slot.RequestIndex] = DriverReadValue(
                                            slot.OriginalAddress, std::any(),
                                            DriverErrorCode::InternalError,
                                            "Buffer slice out of range.", "SliceOutOfRange");
                                        continue;
                                    }

                                    auto slice = dataSpan.subspan(
                                        static_cast<size_t>(slot.RelOffset),
                                        static_cast<size_t>(slot.ByteLength));
                                    auto val = S7Decoder::Decode(
                                        slice, slot.Kind, slot.BitIndex, slot.StringLength);

                                    results[slot.RequestIndex] = DriverReadValue(
                                        slot.OriginalAddress, val,
                                        DriverErrorCode::None, "", std::nullopt);
                                }
                                catch (const std::exception& exSlot)
                                {
                                    results[slot.RequestIndex] = DriverReadValue(
                                        slot.OriginalAddress, std::any(),
                                        DriverErrorCode::ProtocolError,
                                        "Decode failed: " + std::string(exSlot.what()),
                                        typeid(exSlot).name());
                                }
                            }
                        }
                        catch (const OperationCanceledException&)
                        {
                            SetLastError(DriverErrorCode::Canceled, "ReadMany canceled.", std::nullopt);
                            throw;
                        }
                        catch (const std::exception& ex)
                        {
                            auto [code, message, vendor] = MapException(ex,
                                "ReadMany(Block: DB" + std::to_string(block.Db)
                                + " [" + std::to_string(block.Start) + ".."
                                + std::to_string(block.Start + block.Length) + "])");
                            SetLastError(code, message, vendor);

                            for (int slotIndex : block.SlotIndices)
                            {
                                const auto& slot = plan.Slots[slotIndex];
                                results[slot.RequestIndex] = DriverReadValue(
                                    slot.OriginalAddress, std::any(), code, message, vendor);
                            }

                            if (IsConnectionClass(code))
                            {
                                EnqueueState(eventsToRaise, DriverConnectionState::Disconnected,
                                             code, message, vendor);
                                disconnected = true;
                                disconnectMsg = message;
                            }
                        }
                    }

                    for (const auto& inv : plan.InvalidRequests)
                        results[inv.RequestIndex] = DriverReadValue(
                            inv.OriginalAddress, std::any(),
                            inv.ErrorCode, inv.Message, inv.VendorCode);

                    if (disconnected)
                    {
                        for (size_t i = 0; i < results.size(); ++i)
                        {
                            if (results[i].ErrorCode == DriverErrorCode::None
                                && results[i].Value.has_value())
                                continue;
                            if (results[i].Address.Address.empty() && results[i].Message.empty())
                            {
                                auto addr = requests[i].Address.has_value()
                                    ? requests[i].Address.value() : DriverAddress{};
                                results[i] = DriverReadValue(addr, std::any(),
                                    DriverErrorCode::NotConnected, disconnectMsg, "Disconnected");
                            }
                        }
                    }
                    else
                    {
                        for (size_t i = 0; i < results.size(); ++i)
                        {
                            if (results[i].Address.Address.empty() && results[i].Message.empty())
                            {
                                auto addr = requests[i].Address.has_value()
                                    ? requests[i].Address.value() : DriverAddress{};
                                results[i] = DriverReadValue(addr, std::any(),
                                    DriverErrorCode::InternalError, "Result not produced.", "MissingResult");
                            }
                        }
                    }

                    gate_.release();
                    RaiseEvents(eventsToRaise);
                    return DriverResultT<std::vector<DriverReadValue>>::Success(std::move(results));
                }
                catch (const OperationCanceledException&)
                {
                    SetLastError(DriverErrorCode::Canceled, "ReadMany canceled.", std::nullopt);
                    if (acquired) gate_.release();
                    RaiseEvents(eventsToRaise);
                    return DriverResultT<std::vector<DriverReadValue>>::Fail(
                        DriverErrorCode::Canceled, "ReadMany canceled.");
                }
            });
        }

        /// <summary>
        /// 获取单次 ReadBytes 的最大字节数。
        /// 受 S7 PDU 限制，默认 200。
        /// 可由 Settings.MaxReadBlockBytes 覆盖。
        /// </summary>
        int GetMaxBlockBytes() const
        {
            constexpr int fallback = 200;
            return settings_.MaxReadBlockBytes > 0 ? settings_.MaxReadBlockBytes : fallback;
        }

        /// <summary>
        /// 获取合并相邻块时的最大间隙字节数。
        /// 间隙小于等于此值时允许合并，减少 ReadBytes 调用次数。
        /// 默认 4，可由 Settings.ReadMergeGapBytes 覆盖。
        /// </summary>
        int GetMergeGapBytes() const
        {
            constexpr int fallback = 4;
            return settings_.ReadMergeGapBytes >= 0 ? settings_.ReadMergeGapBytes : fallback;
        }

        /// <summary>
        /// 单点写入：将 value 写入指定 PLC 地址。
        /// 调用 S7.Net WriteAsync，支持 Bool、Word、Real 等类型。
        /// 需先 Connect，否则返回 NotConnected。
        /// </summary>
        std::future<DriverResult> WriteAsync(
            const DriverWriteRequest& request, std::stop_token ct = {})
        {
            return std::async(std::launch::async, [this, request, ct]() -> DriverResult
            {
                ThrowIfDisposed();

                if (!request.Address.has_value() || request.Address->Address.empty())
                    return DriverResult::Fail(DriverErrorCode::InvalidArgument, "address is null/empty.");

                if (!request.Value.has_value())
                    return DriverResult::Fail(DriverErrorCode::InvalidArgument, "value is null.");

                auto eventsToRaise = std::vector<DriverConnectionStateChangedEvent>();
                bool acquired = false;

                try
                {
                    gate_.acquire();
                    acquired = true;

                    if (!EnsureConnectedAndConvergeStateIfNeeded(eventsToRaise))
                    {
                        SetLastError(DriverErrorCode::NotConnected, "Driver is not connected.", std::nullopt);
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Fail(DriverErrorCode::NotConnected, "Driver is not connected.");
                    }

                    try
                    {
                        plc_->WriteAsync(request.Address->Address, request.Value, ct).get();
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Success();
                    }
                    catch (const OperationCanceledException&)
                    {
                        SetLastError(DriverErrorCode::Canceled, "Write canceled.", std::nullopt);
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Fail(DriverErrorCode::Canceled, "Write canceled.");
                    }
                    catch (const std::exception& ex)
                    {
                        auto [code, message, vendor] = MapException(ex,
                            "Write(" + request.Address->Address + ")");

                        SetLastError(code, message, vendor);

                        if (IsConnectionClass(code))
                            EnqueueState(eventsToRaise, DriverConnectionState::Disconnected,
                                         code, message, vendor);

                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Fail(code, message, vendor);
                    }
                }
                catch (const OperationCanceledException&)
                {
                    SetLastError(DriverErrorCode::Canceled, "Write canceled.", std::nullopt);
                    if (acquired) gate_.release();
                    RaiseEvents(eventsToRaise);
                    return DriverResult::Fail(DriverErrorCode::Canceled, "Write canceled.");
                }
            });
        }

        /// <summary>
        /// 批量写入多个点位，逐个调用 WriteAsync。
        /// 支持部分成功：部分失败时返回 PartialFailure，并汇总错误列表。
        /// 若因断开导致全部失败，返回 Disconnected。
        /// </summary>
        std::future<DriverResult> WriteManyAsync(
            const std::vector<DriverWriteRequest>& requests, std::stop_token ct = {})
        {
            return std::async(std::launch::async, [this, requests, ct]() -> DriverResult
            {
                ThrowIfDisposed();

                if (requests.empty())
                    return DriverResult::Success();

                auto eventsToRaise = std::vector<DriverConnectionStateChangedEvent>();
                bool acquired = false;

                try
                {
                    gate_.acquire();
                    acquired = true;

                    if (!EnsureConnectedAndConvergeStateIfNeeded(eventsToRaise))
                    {
                        SetLastError(DriverErrorCode::NotConnected, "Driver is not connected.", std::nullopt);
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Fail(DriverErrorCode::NotConnected, "Driver is not connected.");
                    }

                    std::vector<std::string> errors;
                    auto worst = DriverErrorCode::None;
                    bool disconnected = false;
                    std::string disconnectMsg = "Aborted due to disconnect.";
                    auto disconnectCode = DriverErrorCode::None;
                    int executed = 0;
                    int success = 0;

                    for (size_t i = 0; i < requests.size(); ++i)
                    {
                        if (ct.stop_requested())
                            throw OperationCanceledException("WriteMany canceled.");

                        const auto& req = requests[i];

                        if (disconnected)
                        {
                            errors.push_back("[" + std::to_string(i)
                                + "] Skipped (disconnected): "
                                + (req.Address.has_value() ? req.Address->Address : ""));
                            worst = MaxSeverity(worst, DriverErrorCode::NotConnected);
                            continue;
                        }

                        if (!req.Address.has_value() || req.Address->Address.empty())
                        {
                            errors.push_back("[" + std::to_string(i) + "] Invalid address.");
                            worst = MaxSeverity(worst, DriverErrorCode::InvalidArgument);
                            continue;
                        }

                        if (!req.Value.has_value())
                        {
                            errors.push_back("[" + std::to_string(i) + "] "
                                + req.Address->Address + " -> InvalidArgument: value is null.");
                            worst = MaxSeverity(worst, DriverErrorCode::InvalidArgument);
                            continue;
                        }

                        executed++;

                        try
                        {
                            plc_->WriteAsync(req.Address->Address, req.Value, ct).get();
                            success++;
                        }
                        catch (const OperationCanceledException&)
                        {
                            SetLastError(DriverErrorCode::Canceled, "WriteMany canceled.", std::nullopt);
                            throw;
                        }
                        catch (const std::exception& exPoint)
                        {
                            auto [code, message, vendor] = MapException(exPoint,
                                "Write(" + req.Address->Address + ")");

                            errors.push_back("[" + std::to_string(i) + "] "
                                + req.Address->Address + " -> "
                                + std::to_string(static_cast<int>(code)) + ": " + message);
                            worst = MaxSeverity(worst, code);
                            SetLastError(code, message, vendor);

                            if (IsConnectionClass(code))
                            {
                                EnqueueState(eventsToRaise, DriverConnectionState::Disconnected,
                                             code, message, vendor);
                                disconnected = true;
                                disconnectMsg = message;
                                disconnectCode = code;
                            }
                        }
                    }

                    if (errors.empty())
                    {
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Success();
                    }

                    if (disconnected && success == 0 && disconnectCode != DriverErrorCode::None)
                    {
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Fail(disconnectCode,
                            "WriteMany failed due to disconnect (no successful writes). Reason: " + disconnectMsg,
                            "Disconnected");
                    }

                    std::string resultMsg = (disconnected
                        ? "WriteMany partial failure (disconnected, worst="
                        : "WriteMany partial failure (worst=")
                        + std::to_string(static_cast<int>(worst))
                        + ", executed=" + std::to_string(executed)
                        + ", success=" + std::to_string(success) + "): ";

                    for (size_t i = 0; i < errors.size(); ++i)
                    {
                        if (i > 0) resultMsg += " | ";
                        resultMsg += errors[i];
                    }
                    if (disconnected)
                        resultMsg += " | DisconnectReason: " + disconnectMsg;

                    gate_.release();
                    RaiseEvents(eventsToRaise);
                    return DriverResult::Fail(DriverErrorCode::PartialFailure, resultMsg);
                }
                catch (const OperationCanceledException&)
                {
                    SetLastError(DriverErrorCode::Canceled, "WriteMany canceled.", std::nullopt);
                    if (acquired) gate_.release();
                    RaiseEvents(eventsToRaise);
                    return DriverResult::Fail(DriverErrorCode::Canceled, "WriteMany canceled.");
                }
            });
        }

        /// <summary>
        /// 健康检查：探测 PLC 连接是否正常。
        /// 若配置了 HealthCheckAddress，则读取该点；否则仅检查 _plc.IsConnected。
        /// Timeout 等错误会更新 LastError，但不一定改变 ConnectionState。
        /// </summary>
        std::future<DriverResult> HealthCheckAsync(std::stop_token ct = {})
        {
            return std::async(std::launch::async, [this, ct]() -> DriverResult
            {
                ThrowIfDisposed();

                auto eventsToRaise = std::vector<DriverConnectionStateChangedEvent>();
                bool acquired = false;

                try
                {
                    gate_.acquire();
                    acquired = true;

                    if (!EnsureConnectedAndConvergeStateIfNeeded(eventsToRaise))
                    {
                        SetLastError(DriverErrorCode::NotConnected, "Driver is not connected.", std::nullopt);
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Fail(DriverErrorCode::NotConnected, "Driver is not connected.");
                    }

                    if (settings_.HealthCheckAddress.has_value()
                        && !settings_.HealthCheckAddress->empty())
                    {
                        try
                        {
                            plc_->ReadAsync(*settings_.HealthCheckAddress, ct).get();
                            gate_.release();
                            RaiseEvents(eventsToRaise);
                            return DriverResult::Success();
                        }
                        catch (const OperationCanceledException&)
                        {
                            SetLastError(DriverErrorCode::Canceled, "HealthCheck canceled.", std::nullopt);
                            gate_.release();
                            RaiseEvents(eventsToRaise);
                            return DriverResult::Fail(DriverErrorCode::Canceled, "HealthCheck canceled.");
                        }
                        catch (const std::exception& ex)
                        {
                            auto [code, message, vendor] = MapException(ex,
                                "HealthCheck(Read:" + *settings_.HealthCheckAddress + ")");

                            SetLastError(code, message, vendor);

                            if (IsConnectionClass(code))
                                EnqueueState(eventsToRaise, DriverConnectionState::Disconnected,
                                             code, message, vendor);
                            else if (code == DriverErrorCode::Timeout) {}
                            else
                                EnqueueState(eventsToRaise, DriverConnectionState::Faulted,
                                             code, message, vendor);

                            gate_.release();
                            RaiseEvents(eventsToRaise);
                            return DriverResult::Fail(code, message, vendor);
                        }
                    }

                    if (plc_->IsConnected())
                    {
                        gate_.release();
                        RaiseEvents(eventsToRaise);
                        return DriverResult::Success();
                    }

                    auto msg = std::string("HealthCheck: IsConnected=false");
                    SetLastError(DriverErrorCode::NotConnected, msg, "IsConnected=false");
                    EnqueueState(eventsToRaise, DriverConnectionState::Disconnected,
                                 DriverErrorCode::NotConnected, msg, "IsConnected=false");
                    gate_.release();
                    RaiseEvents(eventsToRaise);
                    return DriverResult::Fail(DriverErrorCode::NotConnected, msg, "IsConnected=false");
                }
                catch (const OperationCanceledException&)
                {
                    SetLastError(DriverErrorCode::Canceled, "HealthCheck canceled.", std::nullopt);
                    if (acquired) gate_.release();
                    RaiseEvents(eventsToRaise);
                    return DriverResult::Fail(DriverErrorCode::Canceled, "HealthCheck canceled.");
                }
            });
        }

        /// <summary>
        /// 释放驱动实例。
        /// 等待当前 IO 完成后关闭 PLC 连接，释放 gate。
        /// 仅允许调用一次，重复调用无副作用。
        /// </summary>
        std::future<void> DisposeAsync()
        {
            return std::async(std::launch::async, [this]()
            {
                if (disposed_.exchange(1, std::memory_order_acq_rel) == 1) return;

                auto eventsToRaise = std::vector<DriverConnectionStateChangedEvent>();

                try
                {
                    gate_.acquire();

                    try
                    {
                        if (plc_->IsConnected())
                        {
                            EnqueueState(eventsToRaise, DriverConnectionState::Disconnecting,
                                         DriverErrorCode::None, "Disposing: disconnecting...");
                            plc_->Close();
                        }

                        SetLastError(DriverErrorCode::None, "", std::nullopt);
                        EnqueueState(eventsToRaise, DriverConnectionState::Disconnected,
                                     DriverErrorCode::None, "Disposed");
                    }
                    catch (const std::exception& ex)
                    {
                        auto [code, message, vendor] = MapException(ex, "Dispose(Disconnect)");
                        SetLastError(code, message, vendor);
                        EnqueueState(eventsToRaise, DriverConnectionState::Faulted, code, message, vendor);
                    }

                    gate_.release();
                }
                catch (...) {}

                RaiseEvents(eventsToRaise);
                plc_.reset();
            });
        }

    private:
        // =========================
        // 私有字段
        // =========================

        std::string deviceId_;
        SiemensS7DriverSettings settings_;
        std::shared_ptr<ILogger<SiemensS7Driver>> logger_;

        std::unique_ptr<S7::Plc> plc_;
        // 初始计数为 1，最大并发数为 1  确保多线程环境下对 PLC 的访问是串行的
        // SemaphoreSlim 是一个轻量级的异步信号量，用于控制同时访问某资源的线程数
        std::binary_semaphore gate_{1};

        // 私有嵌套的 record 类型 表示不可变的数据快照  VendorCode：可空的供应商错误代码
        struct LastErrorSnapshot
        {
            DriverErrorCode Code{DriverErrorCode::None};
            std::string Message;
            std::optional<std::string> VendorCode;
        };
        // 初始值为"无错误"快照   每次发生错误时会替换为新快照
        LastErrorSnapshot lastError_;
        mutable std::mutex lastErrorMutex_;

        // volatile 关键字保证多线程间对该字段的变更立即可见 DriverConnectionState 是一个枚举,初始值为 Disconnected
        std::atomic<DriverConnectionState> state_{DriverConnectionState::Disconnected};

        // 防止重复释放资源
        std::atomic<int> disposed_{0};

        // ReadPlan cache (per driver instance)
        ReadPlanCache readPlanCache_;

        // =========================
        // 私有方法
        // =========================

        void ThrowIfDisposed() const
        {
            if (disposed_.load(std::memory_order_acquire) == 1)
                throw std::runtime_error("Object is disposed: SiemensS7Driver");
        }

        void SetLastError(DriverErrorCode code, const std::string& message,
                          const std::optional<std::string>& vendor)
        {
            std::lock_guard<std::mutex> lock(lastErrorMutex_);
            lastError_ = {code, message, vendor};
        }

        bool EnsureConnectedAndConvergeStateIfNeeded(
            std::vector<DriverConnectionStateChangedEvent>& eventsToRaise)
        {
            if (state_.load(std::memory_order_acquire) != DriverConnectionState::Connected)
                return false;

            if (plc_->IsConnected())
                return true;

            auto msg = std::string("PLC socket disconnected (IsConnected=false).");
            SetLastError(DriverErrorCode::NotConnected, msg, "IsConnected=false");
            EnqueueState(eventsToRaise, DriverConnectionState::Disconnected,
                         DriverErrorCode::NotConnected, msg, "IsConnected=false");
            return false;
        }

        void EnqueueState(std::vector<DriverConnectionStateChangedEvent>& eventsToRaise,
                          DriverConnectionState newState, DriverErrorCode errorCode,
                          const std::string& message,
                          const std::optional<std::string>& vendorCode = std::nullopt)
        {
            state_.store(newState, std::memory_order_release);
            eventsToRaise.emplace_back(deviceId_, newState, errorCode, message, vendorCode);
        }

        void RaiseEvents(std::vector<DriverConnectionStateChangedEvent>& eventsToRaise)
        {
            if (eventsToRaise.empty()) return;

            auto handler = ConnectionStateChanged;
            if (!handler) return;

            for (const auto& ev : eventsToRaise)
            {
                try
                {
                    handler(ev);
                }
                catch (const std::exception& ex)
                {
                    if (logger_)
                        logger_->LogWarning("连接状态变更处理异常，ex: " + std::string(ex.what()));
                }
            }
        }

        std::any ReadValueWithTypeDetectionAsync(
            const DriverAddress& driverAddress, std::stop_token ct)
        {
            const auto& address = driverAddress.Address;
            std::smatch m;

            if (!std::regex_match(address, m, S7AddressPatterns::Dbd()) || m.size() < 3)
                return plc_->ReadAsync(address, ct).get();

            try
            {
                int dbNumber = std::stoi(m[1].str());
                int byteOffset = std::stoi(m[2].str());

                if ((byteOffset & 0x1) != 0)
                    throw std::invalid_argument("Invalid DBD offset (must be even): '" + address + "'.");

                auto bytes = plc_->ReadBytesAsync(
                    S7::DataType::DataBlock, dbNumber, byteOffset, 4, ct).get();

                if (bytes.size() != 4)
                    throw std::runtime_error("Failed to read REAL from '" + address
                        + "': expected 4 bytes, got " + std::to_string(bytes.size()) + ".");

                auto kind = ResolveSingleReadKind(
                    driverAddress.DataType.has_value() ? &driverAddress.DataType.value() : nullptr);

                return S7Decoder::Decode(bytes, kind, std::nullopt, std::nullopt);
            }
            catch (const std::exception&)
            {
                throw;
            }
        }

        static S7ValueKind ResolveSingleReadKind(const std::string* dataType)
        {
            if (!dataType || dataType->empty()) return S7ValueKind::Real;

            auto dt = *dataType;
            size_t first = dt.find_first_not_of(" \t\r\n");
            if (first == std::string::npos) return S7ValueKind::Real;
            size_t last = dt.find_last_not_of(" \t\r\n");
            dt = dt.substr(first, last - first + 1);

            auto ieq = [](const std::string& a, const char* b) -> bool
            {
                size_t i = 0;
                for (; i < a.size() && b[i] != '\0'; ++i)
                    if (std::tolower(static_cast<unsigned char>(a[i])) !=
                        std::tolower(static_cast<unsigned char>(b[i]))) return false;
                return i == a.size() && b[i] == '\0';
            };

            if (ieq(dt, "uint32") || ieq(dt, "dword") || ieq(dt, "udint")) return S7ValueKind::UInt32;
            if (ieq(dt, "int32") || ieq(dt, "dint") || ieq(dt, "long")) return S7ValueKind::Int32;
            if (ieq(dt, "real") || ieq(dt, "float") || ieq(dt, "single")) return S7ValueKind::Real;

            return S7ValueKind::Real;
        }

        static bool IsConnectionClass(DriverErrorCode code)
        {
            return code == DriverErrorCode::NotConnected || code == DriverErrorCode::ConnectFailed;
        }

        struct MappedError
        {
            DriverErrorCode Code;
            std::string Message;
            std::optional<std::string> VendorCode;
        };

        static MappedError MapException(const std::exception& ex, const std::string& op)
        {
            const auto& typeName = typeid(ex).name();

            if (dynamic_cast<const OperationCanceledException*>(&ex))
                return {DriverErrorCode::Canceled, op + ": Canceled.", std::nullopt};

            std::string tn = typeName;
            std::string lowerTn;
            for (char c : tn)
                lowerTn += static_cast<char>(std::tolower(static_cast<unsigned char>(c)));

            bool isPlcRelated = lowerTn.find("plc") != std::string::npos
                || lowerTn.find("s7") != std::string::npos
                || lowerTn.find("socket") != std::string::npos
                || lowerTn.find("timeout") != std::string::npos;

            if (isPlcRelated)
            {
                DriverErrorCode code = (lowerTn.find("timeout") != std::string::npos)
                    ? DriverErrorCode::Timeout : DriverErrorCode::ProtocolError;
                return {code, op + ": PLC/Protocol error. " + std::string(ex.what()), tn};
            }

            return {DriverErrorCode::InternalError, op + ": " + std::string(ex.what()), tn};
        }

        static DriverErrorCode MaxSeverity(DriverErrorCode a, DriverErrorCode b)
        {
            return Rank(a) >= Rank(b) ? a : b;
        }

        static int Rank(DriverErrorCode c)
        {
            switch (c)
            {
                case DriverErrorCode::InternalError:    return 600;
                case DriverErrorCode::ProtocolError:    return 500;
                case DriverErrorCode::Timeout:          return 400;
                case DriverErrorCode::ConnectFailed:    return 350;
                case DriverErrorCode::NotConnected:     return 300;
                case DriverErrorCode::InvalidArgument:  return 200;
                case DriverErrorCode::PartialFailure:   return 150;
                case DriverErrorCode::Canceled:         return 100;
                case DriverErrorCode::None:             return 0;
                default:                                return 50;
            }
        }
    };

} // namespace CytoNiche::Drivers::SiemensS7
