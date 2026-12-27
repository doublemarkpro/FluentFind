# 本地文件搜索引擎验证

2026-12-27，在 Windows 11 x64、普通用户令牌、Rust/Cargo 1.99.1 MSVC 上验证。这里只测试文件名搜索，不读取用户文件内容。没有安装服务、运行上游发行包或调用 Everything。

**建议继续使用 FluentFind 的独立后端。** Find My Files 提供可调用的普通权限扫描器，适合交叉验证搜索结果，但此版本的目录模式缺少实时更新。FindX 的常规 NTFS 建库依赖卷级权限。普通权限下只能承诺覆盖可枚举的路径，不能保证与完整卷索引同样的覆盖率。

## 上游核验

- [Find My Files v0.1.1](https://github.com/34dipity/find-my-files/tree/v0.1.1)（`fa40144`，[Apache-2.0](https://github.com/34dipity/find-my-files/blob/v0.1.1/LICENSE)）。[常规模式](https://github.com/34dipity/find-my-files/blob/v0.1.1/README.md)由服务或提权进程读取 MFT 和 USN。库另有 [walk_scan](https://github.com/34dipity/find-my-files/blob/v0.1.1/engine/crates/fmf-core/src/scan/walk.rs#L1-L75)，普通权限下可遍历指定目录并生成相同格式的查询索引。它会跳过不可读目录，限制递归深度。该版本的[目录变更源](https://github.com/34dipity/find-my-files/blob/v0.1.1/engine/crates/fmf-core/src/engine/watch.rs#L1-L17)只返回空批次，长期使用需要补充监控和索引校准。实测只用其 Rust 核心和本目录自写适配器。
- [FindX v2.8.7](https://github.com/chaojimct/findx/tree/v2.8.7)（`01891f7`，[MIT 或 Apache-2.0](https://github.com/chaojimct/findx/blob/v2.8.7/Cargo.toml)）。D 盘为固定 NTFS 卷，当前令牌下只读打开原始卷返回 Win32 错误 5。该版本 [NTFS 扫描](https://github.com/chaojimct/findx/blob/v2.8.7/crates/findx2-windows/src/mft.rs#L188-L366)在卷打开失败时返回错误，目录遍历回退适用于其他文件系统或卷成功打开但枚举无结果等情形。本机没有对应服务，未运行其常规建库及查询。它的 [Everything 兼容接口](https://github.com/chaojimct/findx/blob/v2.8.7/crates/findx2-service/src/everything_ipc.rs#L493-L547)对空查询返回空结果，取前 8192 项后才按偏移量截取。这个限制不应套用到 [FindX 自有接口](https://github.com/chaojimct/findx/blob/v2.8.7/crates/findx2-ipc/src/lib.rs)。
- 两个上游工程的本机离线缓存最初分别缺少 `rayon`、`dashmap`。对 Find My Files 单独拉取编译适配器需要的依赖后完成构建。主程序没有链接两个上游工程，研究目录没有包含上游二进制或源代码副本。

## 合成数据实测

在同一临时目录创建 32 个子目录、12,000 个空文件。按名称升序，每次请求 100 条，每项先预热一次，再测 9 次，校验总数与每次返回的完整有序页。下表是一次运行中 Python 调用方观察到的往返中位数，单位为毫秒。

| 查询 | 预期命中 | FluentFind | fmf-core 适配器 |
|---|---:|---:|---:|
| win | 3,000 | 0.477 | 0.299 |
| 预算 | 3,000 | 0.508 | 0.336 |
| ext:dll | 4,000 | 0.521 | 0.260 |
| ffitem- | 12,000 | 0.516 | 0.335 |
| ffitem-，偏移 10,000 | 12,000 | 0.464 | 0.383 |
| zerozxyz | 0 | 0.104 | 0.197 |

两端六组校验均通过。FluentFind 另用 `page` 命令复用前次查询，偏移 10,000 也通过。适配器只回传文件名，FluentFind 返回完整 JSON 元数据，且第二个进程可能受益于系统缓存。以上数据只用于检查功能与响应量级，不用于引擎排名，也无法推算 537 万条记录的全盘性能。这里没有测界面、在线变更、关机后补扫或完整内存占用。

## 复现

在 `research` 目录下使用 Python 3.10+，先准备本项目本地编译的 Release 后端。只测试 FluentFind 时无需网络。

```powershell
python -X utf8 .\compare.py --engine ..\engine\target\release\fluentfind-engine.exe
```

双端测试还需要 Rust MSVC 工具链、Visual Studio C++ 生成工具、Windows SDK 和网络。脚本在系统临时目录下载并检查固定标签的源码 ZIP，编译仅依赖 `fmf-core` 的适配器，随后运行相同测试。也可用 `--source-zip` 指定已下载的同一份官方源码 ZIP。两个脚本使用独立临时数据目录，并在正常结束后清理。只传入本地可信构建。

```powershell
python -X utf8 .\compare_upstream.py --engine ..\engine\target\release\fluentfind-engine.exe
```
