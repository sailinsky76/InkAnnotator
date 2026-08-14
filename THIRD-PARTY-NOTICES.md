# 第三方组件声明

InkAnnotator 本体以 MIT 协议发布。运行与构建过程中用到的第三方组件如下，
均为宽松协议，可用于商业与闭源分发。

## 通过 NuGet 引用（随发布产物一起分发）

| 组件 | 版本 | 协议 | 项目地址 |
|---|---|---|---|
| Docnet.Core | 2.6.0 | MIT | https://github.com/GowenGit/docnet |
| PDFium（由 Docnet.Core 内嵌的原生库） | 随 Docnet.Core | BSD-3-Clause（含少量 Apache-2.0 组成部分） | https://pdfium.googlesource.com/pdfium/ |
| PDFsharp | 6.1.1 | MIT | https://github.com/empira/PDFsharp |
| System.Text.Encoding.CodePages | 8.0.0 | MIT | https://github.com/dotnet/runtime |

> **发布二进制包时请注意**：`publish` 产物里包含 `runtimes/win-x64/native/pdfium.dll`。
> BSD-3-Clause 要求二进制再分发时附带版权声明与许可条款，所以往 GitHub Releases
> 传 zip 时，请把 PDFium 与上述各组件的许可原文一并放进压缩包（例如一个
> `licenses/` 目录），或至少附上本文件。

## 仅作为外部程序调用（不随本项目分发）

| 组件 | 协议 | 说明 |
|---|---|---|
| LibreOffice | MPL-2.0 | 通过 `soffice.exe --headless --convert-to pdf` 以独立进程调用，不链接、不打包、不修改其代码，因此不触发 MPL 的文件级 copyleft 义务。 |
| Microsoft Office | 商业协议 | 通过 `Type.GetTypeFromProgID` + `dynamic` 后期绑定调用 COM，未引用也未分发任何 Interop 程序集。用户需自行持有 Office 授权。 |

## 字体

程序不分发任何字体文件。导出 PDF 时由 `WindowsFontResolver` 从运行机器的
`C:\Windows\Fonts` 读取中文字体（黑体 / 楷体等）并按 PdfSharp 的常规方式嵌入子集，
与其他 Windows 应用生成 PDF 的行为一致。字体本身的嵌入授权由使用者所在环境的
字体许可决定。

## 图标与 Logo

   AI 生成
   `src/InkAnnotator.App/Assets/AppIcon.ico`、`AppLogo.png` 由本项目作者制作，随本项目以 MIT 协议一并授权。


