# C# 调用 C++ 驱动类 — 集成方案

## 背景

原项目基于 C# 的 `SiemensS7Driver`，已将核心逻辑移植为 C++ 版本 `SiemensS7Driver.hpp`。
若要在现有 C# 项目中复用该 C++ 实现，需通过**原生互操作**技术桥接。

---

## 方案一：C++/CLI 桥接（推荐）

C++/CLI 是 Microsoft 的托管 C++ 扩展，可直接在 C++ 中引用 .NET 类型，
同时在内部调用原生 C++ 代码。最贴近原项目结构。

### 步骤

**1. 新建 C++/CLI 类库项目**

```
SiemensS7Bridge/  (C++/CLI 类库项目)
├── SiemensS7Bridge.vcxproj
├── S7DriverWrapper.h       # 桥接头文件
├── S7DriverWrapper.cpp     # 桥接实现
└── app.config              # 平台配置
```

**2. 编写桥接类 (S7DriverWrapper.h)**

```cpp
#pragma once

#include <msclr/gcroot.h>
#include "../SiemensS7Driver.hpp"  // 引用 C++ 原生头文件

using namespace System;
using namespace CytoNiche::Platform::Abstractions::Drivers;

namespace CytoNiche::Drivers::SiemensS7::Bridge {

    /// <summary>
    /// C++/CLI 桥接：将原生 SiemensS7Driver 暴露为托管接口
    /// </summary>
    public ref class ManagedS7Driver : public IDriver
    {
    private:
        // gcroot 在托管堆上持有原生对象指针
        msclr::gcroot<SiemensS7Driver*> _nativeDriver;

    public:
        ManagedS7Driver(String^ deviceId, SiemensS7DriverSettings^ settings, ILogger^ logger)
        {
            // 将托管字符串转为 std::string
            std::string nativeId = msclr::interop::marshal_as<std::string>(deviceId);
            // 将托管 settings 转为原生结构体
            auto nativeSettings = ConvertSettings(settings);
            // 创建原生驱动实例
            _nativeDriver = new SiemensS7Driver(nativeId, nativeSettings, gcnew NativeLogger(logger));
        }

        ~ManagedS7Driver()
        {
            delete _nativeDriver;
            _nativeDriver = nullptr;
        }

        !ManagedS7Driver()
        {
            delete _nativeDriver;
        }

        virtual property Guid DeviceId
        {
            Guid get() override { /* 从原生对象获取 */ }
        }

        virtual property String^ DriverType
        {
            String^ get() override { return "SiemensS7"; }
        }

        // 其余接口方法...（ConnectAsync, ReadAsync 等）
    };
}
```

**3. C# 项目直接引用**

```xml
<ProjectReference Include="..\SiemensS7Bridge\SiemensS7Bridge.vcxproj" />
```

C# 代码无需任何改动，`ManagedS7Driver` 对 C# 而言就是一个纯 .NET 类。

---

## 方案二：P/Invoke + C 导出（轻量）

将 C++ 类编译为 DLL，用 `extern "C"` 导出纯 C 函数，C# 通过 `[DllImport]` 调用。

### 步骤

**1. 导出 C 风格 API**

```cpp
// S7Export.h
extern "C" {
    __declspec(dllexport) void* S7_CreateDriver(const char* ip, int cpuType);
    __declspec(dllexport) int   S7_Connect(void* handle);
    __declspec(dllexport) void  S7_Close(void* handle);
    __declspec(dllexport) void  S7_DestroyDriver(void* handle);
}
```

**2. C# P/Invoke**

```csharp
internal static class S7Native
{
    [DllImport("S7Native.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr S7_CreateDriver(string ip, int cpuType);

    [DllImport("S7Native.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int S7_Connect(IntPtr handle);
}
```

**缺点：** 每个异步操作、事件回调需额外封装，工作量大。

---

## 对比

| 方案 | 集成成本 | 性能 | 维护性 | 推荐场景 |
|------|---------|------|--------|---------|
| C++/CLI 桥接 | 中 | 高 | 好 | 已有 C++ 内核，需平滑接入 .NET |
| P/Invoke | 高 | 最高 | 差 | 仅导出少量函数的场景 |

---
