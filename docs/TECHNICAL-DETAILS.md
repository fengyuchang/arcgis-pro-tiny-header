# 技术细节附录

主 README 讲的是结论，这里放**原始证据**。

---

## A. 崩溃转储的 ExceptionStream

`ArcGISPro_13.6.0.59527_0_12_12_2026_11_02_22.dmp` 与其余若干份转储，字段完全一致：

| 字段 | 值 |
|---|---|
| `ExceptionCode` | `0xE0434352` |
| `ExceptionFlags` | `0x00000081` |
| `ExceptionAddress` | `0x00007FFB7D07782A` → `KERNELBASE.dll+0xC782A` |
| `NumberOfParameters` | `5` |
| `Param[0]` | `0xFFFFFFFF8013153A` |
| `Param[4]` | `0x00007FFADB220000` → `coreclr.dll` 基址 |

`0x8013153A` 查表即 `System.InvalidProgramException`。

> `ExceptionAddress` 落在 `KERNELBASE.dll`，是因为 CLR 内部用 `RaiseException` 抛出托管异常，
> 这是正常现象；**真正的方法归属要看托管栈，不要看 faulting module**。

---

## B. 转储里还原出的托管调用栈

从 minidump 的 UTF-16 字符串堆中提取（节选，顺序为栈序）：

```
System.Windows.Threading.ExceptionWrapper.InternalRealCall()
System.Windows.Threading.ExceptionWrapper.TryCatchWhen()
System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
System.Windows.Threading.Dispatcher.ProcessQueue()
System.Windows.Application.RunDispatcher()
System.InvalidProgramException
GeoAgentPro.Agent.LicenseStatus.get_IsValid()
GeoAgentPro.Agent.LicenseService.GetStatus()
GeoAgentPro.Agent.LicenseService.Publish()
GeoAgentPro.Agent.OpsClient.PulseOnceAsync()
GeoAgentPro.Chat.OpsNotificationBridge+<>c.<Initialize>b__4_1()
```

最后两行很关键：崩溃发生在**后台心跳 + 初始化通知桥**这条异步链上，
所以现象是「窗口还没出来就没了」，而不是用户点击某个按钮之后才崩。

---

## C. 方法体字节级对照

目标方法：`GeoAgentPro.Agent.LicenseStatus::get_IsValid`

| 项目 | 值 |
|---|---|
| 元数据 RVA | `0x00170EE0` |
| 文件偏移 | `0x16F0E0` |
| 签名 blob | `20 00 02`（`instance bool`，无参） |
| `MethodAttributes` | `Public, HideBySig, SpecialName` |
| `ImplAttributes` | `IL` |

原始槽位内容（补丁包出厂状态）：

```
0x16F0E0:  1e 17 2a 00 00 00 00 00  22 02 03 7d 84 0f 00 04
           ^^ header  ^^^^^^^^^^^  ^^^^^^^^^^^^^^^^^^^^^^^^^^
           0x1e      5 x nop      下一个方法 set_IsValid
```

header `0x1e` = `(7 << 2) | 0x02` → 声明体长 7；实际可达 IL 只有 `17 2a` 两字节。

---

## D. 对照实验原始输出

全部在 **宿主之外** 用 .NET 8 跑出，排除宿主环境因素。

### D.1 nop 出现在 `ret` 之后

```
nopAfterRet  declared  header  exit  result
          0         2   0x0A      0  OK    get_IsValid() -> True
          1         3   0x0E      1  THROW InvalidProgramException
          2         4   0x12      1  THROW InvalidProgramException
          3         5   0x16      1  THROW InvalidProgramException
          5         7   0x1E      1  THROW InvalidProgramException
```

### D.2 nop 出现在 `ret` 之前（同样字节数）

```
nopBeforeRet  declared  header  exit  result
           1         3   0x0E      0  OK    get_IsValid() -> True
           3         5   0x16      0  OK    get_IsValid() -> True
           5         7   0x1E      0  OK    get_IsValid() -> True
```

### D.3 两种修复

```
FIX A  header 0x0A (declared 2)  IL = 17 2a 00 00 00 00 00   exit 0  -> True
FIX B  header 0x1E (declared 7)  IL = 00 00 00 00 00 17 2a   exit 0  -> True
```

### D.4 用无关方法做同样的改写

把 `get_Message`（与被许可逻辑毫无关系）改成同样的形态，同样抛 `InvalidProgramException`。
说明这**不是防篡改检测**，纯粹是 IL 结构非法。

---

## E. 检测判据的调优过程

第一版判据是「第一个终止指令之后还有字节就报警」，在一个 22,080 方法体的程序集上
产生 30+ 误报，全部来自正常的多返回路径方法，例如：

```
<>c::<CommitWorking>b__9_1    declared=20  terminalEnd=18  trailing=2  nonNop=2
```

这类方法在第一个 `ret` 之后还有 `ldc.i4.0 / ret` 之类的第二返回路径，完全合法。

收紧后的判据要求**三条同时满足**：

1. 只有一个终止指令
2. 该终止指令不是最后一条指令
3. 其后的**全部**字节都是 `0x00`

结果：22,080 个方法体中**精确命中 1 个**，零误报。

```
method bodies: 22080   tiny headers: 13704   dead-tail defects: 1   undecoded: 0
  GeoAgentPro.Agent.LicenseStatus::get_IsValid   file=0x16F0E0 header=0x1E declared=7 tail=5
```

---

## F. 排除「主程序 DLL 有问题」的证据

这个判断曾经误导了整条排查路线，值得单独记录。

被替换的 `AfCore.dll` 静态特征确实异常：

| 特征 | 原版 3.6.0 | 被替换版 |
|---|---|---|
| 文件大小 | 7,002,520 | 19,367,424 |
| 节区数 | 11 | 16 |
| 原 11 节区 `rawsize` | 均有值 | **全部 0** |
| 新增节名 | — | `.SJ#` / `.AyE` / `.5[N` |
| 新增节权限 | — | `.5[N` = `0x68000060`（RWX） |
| 入口点 | `0x315BC0`（`.text` 内） | `0x1E06D00`（解壳桩） |
| 导出表 | 3304 | **3304，完全一致** |

但运行时证据推翻了这个怀疑：

- 崩溃转储中 `AfCore.dll` 映像大小 = **38,584,320 字节** → 它每次都成功映射进内存
- 所有转储的 faulting module 都是 `KERNELBASE.dll`（CLR 抛异常的正常落点），**从不是 AfCore**
- 手动 `LoadLibrary` 在安装目录下加载成功，解壳桩执行正常

**结论：静态 PE 异常 ≠ 运行时损坏。加壳程序被当作「文件坏了」是常见误判。**

---

## G. 修复后必须做的事

改完 DLL 直接重启宿主是不够的，程序集缓存会让运行时继续用旧副本：

```
%LOCALAPPDATA%\ESRI\ArcGISPro\AssemblyCache\{GUID}\
```

清掉该目录下的缓存子目录，再启动宿主。验证方式：

```
ilprobe scan <installed-dll>                              # 必须报 0 个 defect
ilprobe probe <installed-dll> --type <T> --method <M>     # 必须 exit 0
```
