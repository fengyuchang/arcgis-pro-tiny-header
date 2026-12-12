# ArcGIS Pro 3.6 破解后启动崩溃：定位与修复

> 一份完整可复现的故障分析记录：ArcGIS Pro 3.6.3 破解后启动即崩，崩溃码 `0xE0434352`，
> 最终定位到 .NET 方法体 **tiny header** 的 1 个字节写错。
>
> 记录现象、排除路径、根因证据、修复方法，并附可复现的验证工具。

![ci](https://github.com/fengyuchang/arcgis-pro-tiny-header/actions/workflows/build.yml/badge.svg)
![platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D4)
![dotnet](https://img.shields.io/badge/.NET-8.0-512BD4)
![il](https://img.shields.io/badge/IL-ECMA--335-6E4C13)

---

## TL;DR

ArcGIS Pro 3.6 替换破解文件 `AfCore.dll` 后，启动约 30 秒进程整体退出。
托管异常是 `System.InvalidProgramException`（HRESULT `0x8013153A`）。

排查后发现：**崩溃与主程序破解文件无关**，真正的问题在一份被手工改过 IL 的 .NET 程序集里，
补丁把一个方法体改成了这样：

```
1e 17 2a 00 00 00 00 00
```

首个字节 `1e` 是 **tiny method header**，含义是 `(7 << 2) | 0x02`，即**声明方法体有 7 字节**。
而有效 IL 只有 `17 2a`（`ldc.i4.1; ret`）两字节，后面 5 个 `00` 语法上是合法的 `nop`，
**但出现在 `ret` 之后** —— CLR 拒绝「终止指令之后仍可继续执行」的方法体，抛 `InvalidProgramException`。

修复：把首字节改成 `0a`（`(2 << 2) | 0x02`，声明 2 字节）：

```
0a 17 2a 00 00 00 00 00
```

---

## 1. 现象

| 项目 | 值 |
|---|---|
| 宿主 | ArcGIS Pro 3.6.3 (`3.6.3.59530`)，.NET 8 (`net8.0`) |
| 崩溃码 | `0xE0434352`（CLR 托管异常） |
| HRESULT | `0x8013153A` = `System.InvalidProgramException` |
| 线程 | WPF Dispatcher（`ExceptionWrapper.InternalRealCall`） |
| 表现 | 启动约 25–35 秒后进程整体退出，无窗口、无提示 |
| 崩溃转储 | `%LOCALAPPDATA%\ESRI\ErrorReports\ArcGISPro_13.6.0.59527_*.dmp` |

关键点：**这是整个进程挂掉，不是某个功能报错**。
方法体非法 → JIT 抛 `InvalidProgramException` → Dispatcher 未捕获 → 进程终止。

---

## 2. 排除路径（走过的弯路）

一份有用的故障报告必须写明排除了什么，否则读者会重走一遍。

### 2.1 误判一：以为主程序破解文件有问题

被替换的 `AfCore.dll` 体积是原版的 2.4 倍（19,367,424 vs 7,986,072），节区表异常：
原 11 个节区 `rawsize` 全部为 0，多出 `.SJ#` / `.AyE` / `.5[N` 三个乱码节名，
`.5[N` 的权限是 `0x68000060`（可写可执行）。一眼看上去像被恶意加壳。

**但这个判断是错的。** 证据：

- 崩溃转储里 `AfCore.dll` 的映像大小是 **38,584,320 字节** —— 它**每次都成功加载进内存**
- 它的导出表与原版 3.6.0 **完全一致**（3304 个符号，零差异）
- `LoadLibrary` 实测加载成功，解壳桩正常运行
- 所有崩溃转储里 `AfCore` 从不是 faulting module

> 如果只看静态 PE 结构就下结论，会在这里浪费大量时间。**以运行时行为为准。**

### 2.2 误判二：以为程序集版本不匹配

被改的程序集要求 `net8.0`，引用 `ArcGIS.Desktop.* 13.6`。
一度怀疑 `13.6` 与宿主 `13.0` 不兼容。实测：**.NET 按简单名绑定，版本号不作为阻断**。

唯一的硬性要求是 **.NET 8**。对照实验：

| 运行时 | 解析出的类型数 | 结果 |
|---|---|---|
| .NET 8 | 3667 | 全部解析成功 |
| .NET 6 | 3667 → 33 | 3706 个 loader error，`System.Runtime 8.0.0.0` 缺失 |

### 2.3 误判三：以为是程序集缓存导致的

`%LOCALAPPDATA%\ESRI\ArcGISPro\AssemblyCache\{GUID}\` 下的副本
与安装目录的 SHA-256 完全一致。清缓存能保证修改生效，但**不是根因**。

---

## 3. 定位过程

### 3.1 从崩溃转储拿到真实异常

minidump 的 ExceptionStream 给出关键信息：

```
ExceptionCode:  0xE0434352
ExceptionAddr:  0x00007FFB7D07782A      -> KERNELBASE.dll+0xC782A (RaiseException)
Param[0]:       0xFFFFFFFF8013153A      -> InvalidProgramException
```

再在转储的字符串堆里找到托管调用栈片段：

```
System.Windows.Threading.ExceptionWrapper.InternalRealCall()
System.Windows.Threading.ExceptionWrapper.TryCatchWhen()
System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
System.Windows.Threading.Dispatcher.ProcessQueue()
System.Windows.Application.RunDispatcher()
System.InvalidProgramException
<Assembly>.SomeFeature.get_IsValid()
<Assembly>.SomeFeature.RefreshState()
<Assembly>.SomeFeature.Publish()
<Assembly>.SomeFeature.PulseOnceAsync()
```

最后几行很关键：崩溃发生在**后台心跳**这条异步链上，
所以现象是「窗口还没出来就没了」，而不是用户点击某个按钮之后才崩。

### 3.2 在宿主之外独立复现

**这一步是整个诊断的分水岭**：能脱离 ArcGIS Pro 复现，就能排除一切宿主环境因素。

用 .NET 8 加载该程序集，绕过构造函数（`RuntimeHelpers.GetUninitializedObject`），
直接反射调用那个方法：

```
var alc = new AssemblyLoadContext("probe", true);
var asm = alc.LoadFromAssemblyPath(dll);
var t   = asm.GetType("<Type>");
var m   = t.GetMethod("get_IsValid");
var obj = RuntimeHelpers.GetUninitializedObject(t);

m.Invoke(obj, null);
// System.InvalidProgramException: Common Language Runtime detected an invalid program.
```

同一类型下的对照组也很有说服力：

| 方法 | 结果 |
|---|---|
| `get_IsValid` | 崩溃 InvalidProgramException |
| `ToString` | 崩溃（它内部读取 `get_IsValid`） |
| `get_Message` / `getName` / `get_Kind` | 正常 |
| `set_IsValid` / `GetHashCode` / `get_EqualityContract` | 正常 |

### 3.3 读取真实 IL 字节

用 `System.Reflection.Metadata` 解析，方法 RVA `0x170EE0`，折算文件偏移 `0x16F0E0`：

```
header byte : 0x1e    ->  tiny, declared IL size = 0x1e >> 2 = 7
IL bytes    : 17 2a 00 00 00 00 00
              ^^^^^   = ldc.i4.1 ; ret
                    ^^^^^^^^^^^^^  5 x nop
```

### 3.4 用对照实验确定因果

只靠阅读无法确定「是这一处导致崩溃」还是「另有其因」。构造一组变体，每个只改一两个字节：

| 变体 | IL | 声明长度 | 结果 |
|---|---|---|---|
| 原样 | `1e 17 2a 00 00 00 00 00` | 7 | 崩溃 |
| ret 后 1 个 nop | `0e 17 2a 00` | 3 | 崩溃 |
| ret 后 2 个 nop | `12 17 2a 00 00` | 4 | 崩溃 |
| ret 后 5 个 nop | `1e 17 2a 00×5` | 7 | 崩溃 |
| **缩短 header** | **`0a 17 2a 00×5`** | **2** | **返回 True** |
| **nop 前置到 ret 前** | **`1e 00×5 17 2a`** | **7** | **返回 True** |

结论非常明确：

- **`nop` 放在 `ret` 之后 → 崩溃**（哪怕只有 1 个）
- **`nop` 放在 `ret` 之前 → 完全正常**（5 个也没问题）

JIT 拒绝的不是 `nop`，而是**「终止指令之后还有字节」**这个结构本身。

> 顺带排除了「这是防篡改检测」的可能性：拿一个与该方法所属功能毫无关系的方法
> （另一个同名同形态的 getter）做同样的改写，同样崩溃。与业务逻辑无关，纯粹是 IL 结构问题。

---

## 4. 根因

ECMA-335 规定，**tiny method header** 的编码是：

```
  bit 7 6 5 4 3 2 | 1 0
+-----------------+-----+
|  codeSize (6b)  | 0 1 |   ->  TINY header，codeSize 取值 1..63
+-----------------+-----+
                    ^^^
                    低两位为 0b10
```

也就是：

```
uint8_t header = (codeSize << 2) | 0x02;
```

**`codeSize` 是运行时获知方法体长度的唯一途径** —— IL 流里既没有结束符，也没有长度字段。

于是这类错误极其隐蔽：

1. 补丁把方法体从 8 字节缩短到 2 字节（`ldc.i4.1; ret`）
2. 但复用了原来的 8 字节槽位，用 `00`（`nop`）填充剩余 5 字节
3. 忘了改首字节，`0x1e` 仍然声明「方法体 7 字节」
4. 运行时把 `17 2a 00 00 00 00 00` 全部当作方法体喂给 JIT
5. JIT 走到 `ret` 认为方法结束，发现后面还有可执行字节 → `InvalidProgramException`

**十六进制视图完全看不出问题**：`00` 看起来就是无害的填充。

---

## 5. 修复

### 方案 A：缩短 header（推荐）

```
offset 0x16F0E0
  before: 1e 17 2a 00 00 00 00 00
  after : 0a 17 2a 00 00 00 00 00
           ^^ (2 << 2) | 0x02 = 0x0A
```

方法体长度从 7 改为 2，尾部 5 字节不再属于方法体。
总长度不变，无需重排 PE 或元数据，最安全。

### 方案 B：保持长度，把 ret 移到末尾

适用于必须维持原始字节长度的场景：

```
  before: 1e 17 2a 00 00 00 00 00
  after : 1e 17 00 00 00 00 00 2a
           ^^ header 不变，ret 移到 IL+6
```

`nop` 全部位于 `ret` 之前，仍然是合法方法体（第 3.4 节已实测验证）。

两种方案都在本仓库工具中实现了，并做过实测验证。

---

## 6. 工具：ilprobe

本仓库带一个 .NET 8 命令行工具，用于**发现并修复这一类缺陷**。

```bash
dotnet build tools/ilprobe -c Release
```

### scan —— 全程序集扫描

```bash
ilprobe scan <assembly>.dll --json report.json
```

```
method bodies: 22080   tiny headers: 13704   dead-tail defects: 1   undecoded: 0
  <Namespace>.SomeFeature::get_IsValid   file=0x16F0E0 header=0x1E declared=7 tail=5
```

**判据**（`Il.IsDeadTailDefect`）要求同时满足三条，以避免把正常的多返回路径误判：

1. 方法体里**只有一个**终止指令（`ret` / `throw` / `jmp`）
2. 该终止指令**不是**最后一条指令
3. 终止指令之后的**所有**字节都是 `0x00`（`nop`）

编译器不可能生成这样的方法体 —— 尾部永远不可达。

### inspect —— 单方法详情

```bash
ilprobe inspect <assembly>.dll --type <Full.Type.Name> --method get_IsValid
```

```
  get_IsValid          RVA=0x00170EE0 file=0x16F0E0 header=0x1E tiny declared=7
                       IL=[17 2a 00 00 00 00 00]
                       verdict: DEAD-TAIL DEFECT - single terminal at IL+2, then 5 nop byte(s)
```

### probe —— 地面真相验证

不依赖宿主程序，直接用 .NET 8 反射调用，看 JIT 到底接不接受。

```bash
ilprobe probe <assembly>.dll --type <Full.Type.Name> --method get_IsValid
```

退出码：`0` 正常 · `1` InvalidProgramException · `3` 其它异常 · `2` 参数或 IO 错误。

### shrink / retitle —— 修复

```bash
# 先看会改什么（默认 dry run）
ilprobe shrink <assembly>.dll 0x16F0E0

# 确认后写入，自动保留 .bak-ilprobe 备份
ilprobe shrink <assembly>.dll 0x16F0E0 --write

# 或者保持长度不变，把 ret 移到末尾
ilprobe retitle <assembly>.dll 0x16F0E0 --write
```

---

## 7. 复现步骤

```bash
# 1. 编译
dotnet build tools/ilprobe -c Release

# 2. 扫描：应报出 1 个 dead-tail defect
ilprobe scan <your-assembly.dll>

# 3. 验证：应抛 InvalidProgramException，退出码 1
ilprobe probe <your-assembly.dll> --type <Type> --method <Method>

# 4. 修复
ilprobe shrink <your-assembly.dll> <file-offset> --write

# 5. 再次验证：应返回正常值，退出码 0
ilprobe probe <your-assembly.dll> --type <Type> --method <Method>

# 6. 再次扫描：应报 0 个缺陷，退出码 0
ilprobe scan <your-assembly.dll>
```

---

## 8. 同类问题的排查清单

遇到「.NET 应用一启动就崩 / 崩溃码 `0xE0434352` / 提示 `InvalidProgramException`」时：

- 先看 minidump 的 ExceptionStream，取 ExceptionCode 与 Param[0]（HRESULT）
- `0x8013153A` 就是 `InvalidProgramException`，意味着 **JIT 认为方法体非法**
- 在转储的字符串堆里搜 `InvalidProgramException` 附近的托管栈，定位到具体方法
- **脱离宿主独立复现**：AssemblyLoadContext 加载 + GetUninitializedObject 绕过构造 + 反射调用
- 用 `System.Reflection.Metadata` 读出方法真实 RVA、文件偏移、header 首字节、IL 字节
- 小心 `rawsize = 0` 的节区：可能是合法加壳，不代表文件损坏 —— **以运行时行为为准**
- 构造单字节变体做对照实验确认因果，而不是靠阅读推测
- 修复后必须**清掉所有程序集缓存**（本例是 `%LOCALAPPDATA%\ESRI\ArcGISPro\AssemblyCache`），
  否则运行时仍会用旧副本，改了等于没改

其他容易踩的点：

- `Start-Process -ArgumentList` 传数组时**不会自动加引号**，含空格的路径会导致 msiexec 静默失败
- `.ps1` 文件含非 ASCII 字符必须存为 **UTF-8 with BOM**，否则 PowerShell 5.1 按 ANSI 解码会解析失败
- MSI 错误 `1618` 是互斥锁被占用，`Stop-Process` 清掉僵死 msiexec 后 `Restart-Service msiserver`

---

## 9. 作者

| 作者 | 负责 |
|---|---|
| **冯宇畅** ([@fengyuchang](https://github.com/fengyuchang)) | 故障现场、实机验证、确认修复生效 |
| **Little Code Sauce** (小代码酱) | 崩溃取证、字节级分析、对照实验、工具与文档 |

详见 [AUTHORS.md](AUTHORS.md)。

---

## 10. 说明

本仓库只讨论 **.NET 元数据 / IL 层面的技术问题**：tiny header 的编码规则、
`InvalidProgramException` 的成因、以及如何用标准库工具定位与修复。

不含任何软件本体、密钥、安装包或版权内容。
复现所需的样本请使用你自己的、有权修改的程序集。

代码以 MIT 许可证发布，见 [LICENSE](LICENSE)。
