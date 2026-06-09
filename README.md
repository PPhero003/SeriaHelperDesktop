# 串口助手 Pro

一个基于 .NET 8 和 WPF 开发的 Windows 通信调试工具，支持串口、TCP 与 UDP 通信，并提供协议规则配置、收发日志和 HEX/ASCII 数据处理能力。

## 功能概览

- 串口参数配置、端口扫描、连接与断开
- TCP 客户端、TCP 服务端和 UDP 通信
- ASCII / HEX 数据发送与接收
- 收发字节统计、日志着色与日志管理
- 协议规则的编辑、解析、导入和导出
- 深色 WPF 桌面界面
- 独立的 Web UI 交互原型

## 环境要求

- Windows 10/11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- 可选：Visual Studio 2022，并安装“.NET 桌面开发”工作负载

## 快速开始

在仓库根目录执行：

```powershell
dotnet restore SerialHelper.sln
dotnet build SerialHelper.sln -c Release
dotnet run --project .\SerialHelperDesktop\SerialHelperDesktop.csproj
```

也可以使用 Visual Studio 打开 `SerialHelper.sln`，将 `SerialHelperDesktop` 设为启动项目后运行。

## 发布

生成 Windows x64 独立发布包：

```powershell
dotnet publish .\SerialHelperDesktop\SerialHelperDesktop.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true
```

输出位于 `SerialHelperDesktop/bin/Release/net8.0-windows/win-x64/publish/`。

## 协议规则

`协议规则JSON/` 包含可导入应用的规则示例。应用支持包含单条或多条规则的 JSON 文件，建议先复制示例再按实际设备协议修改。

根目录的 `huilu.json` 是一份原始回路报文结构说明，用于协议分析参考，不是应用的规则导入文件。

## Web UI 原型

根目录中的 `index.html`、`styles.css` 和 `app.js` 是界面设计原型，不是桌面端运行所必需的文件。直接用浏览器打开 `index.html` 即可预览。

## 目录结构

```text
.
├─ SerialHelperDesktop/       WPF 桌面端源码
├─ 协议规则JSON/               协议规则示例
├─ huilu.json                 回路报文结构说明
├─ index.html                 Web UI 原型入口
├─ app.js
├─ styles.css
├─ UI_DESIGN_PROPOSAL.md      界面设计说明
└─ SerialHelper.sln           Visual Studio 解决方案
```

## GitHub Actions

推送或提交 Pull Request 时，工作流会在 Windows 环境中还原依赖并执行 Release 构建。

## 许可证

当前项目尚未指定开源许可证。在添加许可证之前，默认保留所有权利。
