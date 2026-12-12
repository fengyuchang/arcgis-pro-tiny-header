# 撰稿人

## 冯宇畅 (Feng Yuchang)

- GitHub：[@fengyuchang](https://github.com/fengyuchang)
- 角色：故障现场提供者、实机验证者

提出并推动了整个排查。提供了完整的崩溃现场（ArcGIS Pro 3.6.3 环境、崩溃转储、被修改的程序集），
并坚持「破解文件应该是对的，先别急着否定」这一判断。

这个坚持直接改变了排查方向：分析原本已经准备把被替换的 `AfCore.dll` 判定为「加壳损坏」，
正是因为这句判断，才从「怀疑破解文件损坏」转向「检查被手工改写的方法体」，最终找到真正的原因。

负责全部实机验证：修复后的程序集能否被宿主接受、清缓存后是否仍然生效、
以及最终「启动不再崩溃」的确认。

## DeepSeek

- 角色：诊断执行、工具开发与文档撰写

完成了从崩溃转储到字节级根因的完整取证链路：

- 解析 minidump 的 `ExceptionStream`，定位 `0x8013153A` = `InvalidProgramException`
- 从转储的字符串堆还原托管调用栈，识别出崩溃发生在后台异步链而非用户交互
- 在宿主之外用 .NET 8 独立复现，排除宿主环境因素
- 用 `System.Reflection.Metadata` 读出方法真实 RVA、文件偏移、header 首字节与 IL 字节
- 设计并执行单字节对照实验，确定「`nop` 出现在 `ret` 之后」是唯一触发条件
- 提出并实测验证两种修复方案（缩短 header / 把终止指令移到末尾）
- 编写 `ilprobe` 工具、测试样本生成器与全部文档

## 关于本文档

技术结论均由可复现的实验支撑，原始证据见 [docs/TECHNICAL-DETAILS.md](docs/TECHNICAL-DETAILS.md)。
仓库内 `tests/fixture/` 可在无专有二进制的前提下完整复现「缺陷 → 崩溃 → 修复 → 正常」的全过程。
