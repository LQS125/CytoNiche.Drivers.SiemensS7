# C++ 代码开发规范

## 1. 语言标准

- 使用 **C++20** 标准（如条件允许，至少 C++17）
- 编译器：GCC 12+ / Clang 16+ / MSVC 2022+
- 构建系统：CMake 3.20+

## 2. 命名规范

| 类别 | 风格 | 示例 |
|------|------|------|
| 命名空间 | PascalCase，单数 | `CytoNiche::Drivers::SiemensS7` |
| 类 / 结构体 | PascalCase | `class SiemensS7Driver` |
| 函数 / 方法 | PascalCase | `void ConnectAsync()` |
| 局部变量 | camelCase | `int itemCount` |
| 私有成员变量 | 后缀下划线 | `int count_;` |
| 常量 | k + PascalCase | `constexpr int kMaxRetry = 3;` |
| 宏 | UPPER_SNAKE（尽量少用） | `#define S7_MAX_PDU 480` |
| 枚举 | enum class + PascalCase | `enum class S7ValueKind { Bool, Int32 };` |
| 模板参数 | T / K / V 或 PascalCase | `template<typename TKey, typename TValue>` |
| 文件命名 | PascalCase，与主类名一致 | `SiemensS7Driver.hpp` |

### 2.1 命名空间

```cpp
// 命名空间用小写 + 点分隔（类似 C#），或层级嵌套
namespace CytoNiche::Drivers::SiemensS7 {

} // namespace CytoNiche::Drivers::SiemensS7
```

## 3. 文件组织

### 3.1 头文件 (.hpp)

```cpp
#pragma once               // 必须：防止重复包含

#include <vector>          // 标准库头文件
#include <memory>

#include "DriverBase.hpp"  // 项目内部头文件
```

- 每个头文件对应一个逻辑类或一组紧密相关类
- 头文件应自包含（包含自身所需的所有头文件）
- 使用 `#pragma once` 而非 `#ifndef` 宏守卫

### 3.2 源文件 (.cpp)

```cpp
#include "SiemensS7Driver.hpp"  // 先包含对应头文件

#include <algorithm>            // 再包含其他
#include <cstring>

namespace CytoNiche::Drivers::SiemensS7 {

// 实现

}
```

## 4. 代码格式

- 缩进：**4 空格**（不使用 Tab）
- 大括号：**Allman 风格**（括号换行）

```cpp
class SiemensS7Driver
{
public:
    std::future<DriverResult> ConnectAsync(std::stop_token ct = {})
    {
        // ...
    }

private:
    int CalculateBlockSize() const
    {
        // ...
    }
};
```

- 指针/引用标记靠左：`int* ptr`、`const std::string& str`
- 单行 `if` / `for` 仍需使用大括号

```cpp
if (condition)
{
    DoSomething();
}
```

- 避免超过 120 字符的行（必要时可换行对齐）

## 5. 类型与内存管理

### 5.1 优先使用智能指针

```cpp
// 好：所有权清晰
auto driver = std::make_unique<SiemensS7Driver>(...);

// 好：共享所有权
auto shared = std::make_shared<Resource>(...);

// 避免：裸 new / delete
SiemensS7Driver* raw = new SiemensS7Driver(...);
delete raw;
```

### 5.2 传参习惯

```cpp
void Process(const std::string& input);               // 只读 → const ref
void Process(std::string_view input);                  // 只读字符串 → string_view
void Accept(std::unique_ptr<Object> obj);              // 转移所有权 → unique_ptr
void Fill(std::vector<int>& outResult);                // 输出参数 → 非 const ref
DriverResult Build(int count);                         // 返回值 → 值返回（RVO）
void AddItem(Item item);                               // 小对象 → 值传递
```

### 5.3 避免 C 风格数组和指针算式

```cpp
// 好
std::array<int, 4> data = {1, 2, 3, 4};
std::span<const uint8_t> buffer(bytes, length);

// 避免
int data[4];
const uint8_t* ptr = bytes;
```

## 6. 错误处理

### 6.1 使用异常（非 noexcept 路径）

```cpp
void Connect()
{
    if (ipAddress_.empty())
        throw std::invalid_argument("IP address is required");

    auto result = socket_.Open();
    if (!result)
        throw std::runtime_error("Failed to open socket");
}
```

### 6.2 函数式错误码（如预期频繁失败）

```cpp
// 使用 std::optional / 自定义 Result 类型
std::optional<DriverResult> TryConnect();
// 或自定义枚举
DriverErrorCode Connect();
```

### 6.3 异常安全

- RAII 优先：资源在构造函数获取，析构函数释放
- 避免在析构函数中抛出异常
- 使用 ScopeGuard 模式处理需要 finally 的逻辑（C++ 没有 finally）

```cpp
auto guard = std::experimental::scope_exit([&] {
    gate_.Release();
    RaiseEvents(eventsToRaise);
});
```

## 7. 并发

### 7.1 线程安全

```cpp
std::atomic<int> counter_{0};        // 原子变量
mutable std::mutex mutex_;           // 互斥锁
std::shared_mutex rwLock_;           // 读写锁
```

### 7.2 异步操作

```cpp
// 使用 std::future / std::async（或自定义 Task 类型）
std::future<DriverResult> ConnectAsync(std::stop_token ct = {})
{
    return std::async(std::launch::async, [this, ct]() -> DriverResult {
        // ...
    });
}
```

### 7.3 取消语义

- 使用 `std::stop_token` / `std::stop_source`（C++20）
- 不要在取消时"吞掉"异常

```cpp
void Run(std::stop_token st)
{
    while (!st.stop_requested())
    {
        DoWork();
    }
}
```

### 7.4 避免裸线程

```cpp
// 好
std::async(std::launch::async, ...);
std::thread t([...]{ ... }); t.detach(); // 也可但需小心生命周期

// 避免
CreateThread(nullptr, 0, ThreadFunc, nullptr, 0, nullptr);
```

## 8. 现代化写法

### 8.1 使用 C++11/14/17/20 特性

```cpp
auto value = GetResult();                    // auto 类型推导
for (const auto& item : items)               // range-based for
{
    Process(item);
}
if (auto opt = TryGetValue(); opt.has_value()) // if-init
{
    Use(opt.value());
}
std::optional<int> maybeValue;               // optional
std::variant<int, double, Error> result;     // variant
std::any data;                               // any
std::string_view sv = "literal";             // string_view（避免分配）
```

### 8.2 constexpr 与编译期计算

```cpp
constexpr int kBlockSize = 200;
constexpr int MaxValue(int a, int b) { return a > b ? a : b; }
```

### 8.3 结构化绑定

```cpp
auto [code, message, vendor] = MapException(ex, "Connect");
for (const auto& [key, value] : dictionary)
{
    Process(key, value);
}
```

## 9. 注释规范

- **简洁**：只在 WHY 需要说明的地方写注释，不解释 WHAT
- 公开 API 使用 Doxygen 风格

```cpp
/// <summary>
/// 建立与 PLC 的 TCP 连接。
/// 若已处于 Connected 状态，直接返回成功。
/// </summary>
/// <param name="ct">取消令牌</param>
/// <returns>连接结果</returns>
std::future<DriverResult> ConnectAsync(std::stop_token ct = {});
```

- 内部实现不写多余注释，用好的命名自解释

## 10. 禁止 / 避免

| 禁止/避免 | 替代 |
|-----------|------|
| `#define` 常量 | `constexpr` |
| C 风格 `(int*)malloc` | `new` / `std::vector` / 智能指针 |
| `NULL` | `nullptr` |
| `printf` / `sprintf` | `std::format` (C++20) / `std::ostringstream` |
| `using namespace std;` | 显式 `std::` 前缀 |
| 裸 `new` / `delete` | `std::unique_ptr` / `std::shared_ptr` |
| `throw()` 异常规格 | `noexcept` |
| `std::auto_ptr` | `std::unique_ptr` |
| `#include <iostream>` 在头文件中 | 前向声明或使用接口 |
| `friend`（除非绝对必要） | 公开接口 |

## 11. 项目目录结构

```
project/
├── CMakeLists.txt              # 根 CMake
├── include/                    # 公开头文件
│   └── cytoniche/
│       └── drivers/
│           └── s7/
│               ├── SiemensS7Driver.hpp
│               └── SiemensS7DriverSettings.hpp
├── src/                        # 实现文件
│   └── SiemensS7Driver.cpp
├── tests/                      # 单元测试
│   └── SiemensS7DriverTest.cpp
└── third_party/                # 第三方依赖
```

## 12. 测试

- 使用 **Google Test** 或 **Catch2**
- 测试命名：`{ClassName}Test_{Scenario}`

```cpp
TEST(SiemensS7DriverTest, ConnectAsync_InvalidIp_ReturnsError)
{
    // Arrange
    SiemensS7DriverSettings settings;
    settings.IpAddress = "";

    // Act
    auto result = driver.ConnectAsync().get();

    // Assert
    EXPECT_FALSE(result.SuccessFlag);
}
```

## 13. 移植自 C# 的特别约定

从 C# 移植到 C++ 的文件请注意：

| C# 原写法 | C++ 对应 |
|-----------|----------|
| `async ValueTask<T>` | `std::future<T>` |
| `SemaphoreSlim` | 自定义 `SemaphoreSlim` 类 |
| `CancellationToken` | `std::stop_token` |
| `object?` | `std::any` |
| `string?` / `int?` | `std::optional<std::string>` |
| `event EventHandler<T>` | `std::function<void(const T&)>` |
| `nameof(Class)` | 字符串字面量 `"Class"` |

移植时保留原始中文/英文注释，保持逻辑结构一致。
