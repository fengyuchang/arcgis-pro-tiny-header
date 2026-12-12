# 作者

## 主要作者

### 冯宇畅 (Feng Yuchang)

- GitHub：[@fengyuchang](https://github.com/fengyuchang)
- 角色：故障现场的所有者与验证者

提出了问题、提供了完整的崩溃现场（ArcGIS Pro 3.6.3 环境、崩溃转储、被修改的程序集），
并坚持「破解文件应该是对的，先别急着否定」这一判断 —— 这个坚持直接改变了排查方向，
使分析从「怀疑破解文件损坏」转向「检查被手工改写的方法体」，最终找到真正的原因。

负责全部实机验证：修复后的程序集能否被宿主接受、清缓存后是否仍然生效、
以及最终「启动不再崩溃」的确认。

### Little Code Sauce (小代码酱)

- 角色：诊断执行与技术写作

完成了从崩溃转储到字节级根因的完整取证链路：

- 解析 minidump 的 ExceptionStream，定位 `0x8013153A` = `InvalidProgramException`
- 从转储的字符串堆还原托管调用栈
- 在宿主之外用 .NET 8 独立复现，排除宿主环境因素
- 用 `System.Reflection.Metadata` 读出方法真实 RVA、文件偏移、header 首字节与 IL 字节
- 设计并执行单字节对照实验，确定「`nop` 在 `ret` 之后」是唯一触发条件
- 提出并验证两种修复方案
- 编写 `ilprobe` 工具与全部文档

## 关于署名

两人共同完成本次分析；技术结论由可复现的实验支撑，见 [docs/TECHNICAL-DETAILS.md](docs/TECHNICAL-DETAILS.md)。
