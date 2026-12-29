# jessonwilldoTranslator

> 作者：[@jessonwilldo](https://x.com/jessonwilldo)

一个极简、免费、开源的 Windows 桌面 AI 划词 / 悬停翻译小工具。

不限软件——浏览器、X (Twitter)、PDF 论文、VS Code、终端报错、聊天窗口，**指哪翻哪，按一下 `Alt` 键秒出自然人话翻译**，无广告、不收费、直接连你自己的 AI API。

## 核心特点

- **全局跨软件翻译**：不局限于浏览器，Windows 任意窗口划词或悬停按快捷键即可弹出翻译气泡。
- **直连 AI，告别机翻味**：支持流式打字机输出，默认中英互译（其他外语自动翻成自然中文）。
- **内置常用模型预设**：
  - **Gemini 3.5 Flash-Lite / Flash**（可在 Google AI Studio 免费领取 API Key）
  - **DeepSeek**（国内直连，无需代理）
  - **OpenAI**（`gpt-4o-mini` 等）
  - **自定义 OpenAI 兼容接口**（支持硅基流动、火山方舟、Ollama 本地模型等）
- **贴心小功能**：支持美音 / 英音 TTS 朗读、自定义触发快捷键（`Alt` / `Ctrl` / `Shift` / 鼠标侧键）、自定义代理、开机自启、系统托盘常驻。
- **纯本地、零隐私上传**：API Key 仅保存在本机配置文件，不经过任何第三方中转服务器。

## 快速上手

1. 前往右侧 **[Releases](../../releases)** 页面下载最新版 `QuickLensTranslator-v1.0-win-x64.zip` 并解压。
2. 双击运行 `QuickLensTranslator.exe`（程序会常驻右下角系统托盘）。
   > 若系统提示缺少运行库，安装微软官方 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) 即可。
3. 右键系统托盘图标 → 打开 **「设置」**，选择你的模型并填入 API Key：
   - **免费推荐（需代理）**：前往 [Google AI Studio](https://aistudio.google.com/apikey) 免费创建 Gemini API Key。
   - **国内直连推荐**：前往 [DeepSeek 开放平台](https://platform.deepseek.com/) 或 [硅基流动](https://cloud.siliconflow.cn/) 获取 API Key。
4. 点击「测试连接」通过后保存。在任意界面选中文字或将鼠标指向文字，按下 **`Alt`** 键即可弹出翻译气泡。

## 本地编译（开发者）

需要安装 [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)（Windows 10/11）：

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

## License

[MIT](./LICENSE)
