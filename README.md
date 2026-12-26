# LlmChamber

**NuGet一発、ゼロ設定、環境汚染なし** — .NETアプリにローカルLLMを組み込むライブラリ

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-11.0-blue)](https://dotnet.microsoft.com/)

- `dotnet add package LlmChamber` だけで動作。Python・GPU不要
- Ollama / Whisper / Piper / FFmpeg を指定キャッシュへ自動配置（グローバルインストール不要）
- Text・Vision・Speech・Video を提供。音声・動画用バイナリとモデルは各機能の初回処理時に取得
- `IAsyncEnumerable<string>` によるストリーミング応答
- Windowsの初回取得は約38MBの軽量ランタイム（モデルは別）。対応する専用GPUは Vulkan で利用（専用NPU推論は未対応）

## パッケージ

| パッケージ | 用途 |
|---|---|
| `LlmChamber` | コンソール・WebAPI・ヘッドレス |
| `LlmChamber.Wpf` | WPFチャットコントロール |
| `LlmChamber.Avalonia` | Avalonia UIチャットコントロール |
| `LlmChamber.WinForms` | WinFormsチャットパネル |

UIパッケージにCoreは内蔵されています。

## 使い方

```csharp
await using var llm = LlmChamberFactory.Create(o => o.DefaultModel = "gemma4-e2b");

// 単発生成
await foreach (var chunk in llm.GenerateAsync("日本の首都は？"))
    Console.Write(chunk);

// チャット（履歴は自動管理）
var session = llm.CreateChatSession(new ChatOptions { SystemPrompt = "日本語で答えてください。" });
await foreach (var chunk in session.SendAsync("こんにちは！"))
    Console.Write(chunk);
```

初回はOllamaランタイムとモデルを自動取得し、以後はキャッシュを再利用します。進捗は `RuntimeDownloadProgress` / `ModelDownloadProgress` イベントで購読できます。

DI: `services.AddLlmChamber(o => o.DefaultModel = "qwen3.5-2b");` で登録し、`ILocalLlm` を注入します。内部の `HttpClient` は `LlmChamberHttpClients.Downloader` / `Api` のKeyed Servicesを `AddLlmChamber()` の前に登録すると差し替えられます。

### モデル

プリセットID: テキスト `gemma4-e2b`（既定）・`gemma4-e4b`・`qwen3.5-2b`・`phi4-mini`、Vision `gemma3-4b`・`qwen2.5vl-3b`・`llava-7b`。`llama3.2:1b` のようなOllamaタグも直接指定できます。

### 画像入力・音声・動画

```csharp
// Vision（Visionモデルを指定）
llm.GenerateAsync("何が写っていますか？", images: new[] { imageBytes });

// Speech: 初回にwhisper.cpp / Piperと各モデルを取得
var speech = llm.UseSpeech(new SpeechOptions { WhisperModel = WhisperModelSize.Small });
var text = (await speech.TranscribeFileAsync("input.wav")).Text;
byte[] wav = await speech.SpeakAsync("Hello!"); // 既定の音声は英語（日本語に対応する音声はない）

// Media: 初回にFFmpegを取得し、フレームをVisionモデルで解析
var media = llm.UseMedia();
await foreach (var f in media.AnalyzeAsync("video.mp4", prompt: "どんなシーン？"))
    Console.WriteLine($"[{f.Timestamp}] {f.Description}");
```

`UseSpeech()` / `UseMedia()` は同じインスタンスでセッションを再利用し、最初のオプションが使われます。自動取得の対象外環境では `SpeechOptions.WhisperBinaryPath` / `PiperBinaryPath` / `MediaOptions.FFmpegBinaryPath` で実行ファイルを指定してください（Whisperの自動取得はWindows x64、PiperはWindows x64とLinux/macOS、FFmpegはWindows x64とLinux）。

### UIコントロール

WPF・Avaloniaは `<controls:ChatControl x:Name="ChatControl"/>` を配置し、`ChatControl.LlmInstance = llm;` で接続します。

## 設定

```csharp
LlmChamberFactory.Create(o =>
{
    o.DefaultModel = "gemma4-e2b";
    o.RuntimeVariant = RuntimeVariant.Auto;   // Auto / Full / Rocm / CpuOnly
    o.CacheDirectory = "...";                 // 既定は ~/.llmchamber 相当（~ は展開されない）
    o.AutoDownloadRuntime = true;
    o.AutoPullModel = true;
    o.StartupTimeout = TimeSpan.FromSeconds(30);
    o.SharedModelDirectory = null;            // 既存Ollamaとモデルを共有する場合に設定
});
```

- Windowsの `Auto` は `CpuOnly` と同じ軽量構成（x64で約38MB）を取得します。CUDAを含まないだけで、GPUの無効化ではなく、対応する専用GPUは Vulkan で使われます
- NVIDIA GPUでCUDAを使う場合は `Full`（Windows x64で約1.8GB）、AMD GPUでROCmを使う場合は `Rocm`（同 約380MB）を指定してください
- Linuxの `Auto` は Nvidia / Intel で `Full`、AMD で `Rocm`、その他は `CpuOnly`。Linuxの配布物は `CpuOnly` と `Full` で同じため、取得量は減りません
- `AutoDownloadRuntime=false` は取得済みバイナリの版・バリアントの一致が必要です（`CpuOnly` と Windowsの `Auto` は、同じ版なら `Full` / `Rocm` で取得済みのものも使います）
- `AutoPullModel=false` では、モデルを事前に用意するか `llm.Runtime.EnsureModelAsync()` で取得してください
- 独自のポートとモデルディレクトリで動くため、既存のOllamaには干渉しません

## 画像の超解像（Windows任意モジュール）

NuGetの `LlmChamber.SuperResolution` を導入して使います（Windows専用、`net11.0-windows10.0.17763.0` 以上）。

```powershell
dotnet add package LlmChamber.SuperResolution
```

実行アプリには `Microsoft.AI.DirectML` 1.15.4のPackageReferenceと、x64またはARM64のPlatformTargetが必要です。

```csharp
using var session = new SuperResolutionSession(new SuperResolutionOptions
{
    CacheDirectory = cacheDir,
    Model = SuperResolutionModel.RealHatGan, // RealEsrgan / RealHatGanSharper も可
});
var result = await session.UpscaleAsync(rgba32, width, height, progress: null, cancellationToken: ct);
```

入力はRGBA32、出力は縦横4倍です。DirectMLを優先し、GPU初期化に失敗するとCPUで再初期化します（`PreferGpu=false` でCPU指定）。モデルは初回に取得してSHA-256を検証し、`EnsureModelAsync` で事前取得できます。出力上限は `MaximumOutputPixels`（既定64Mi画素）。モデルの配布元は[NOTICE](https://github.com/1llum1n4t1s/LlmChamber/blob/main/src/LlmChamber.SuperResolution/NOTICE.md)（パッケージにも同梱）を参照してください。

## エラー処理

ライブラリは独自にログを出力せず、失敗は例外として伝播します。基底は `LlmChamberException`（`RuntimeInstallException`、`ProcessStartException`、`OllamaApiException` など）です。`UnsupportedPlatformException` だけは `PlatformNotSupportedException` の派生です。記録・通知は呼び出し側で行ってください。

## 動作要件

- .NET 11.0 以上、Windows / macOS / Linux（x64 / arm64）
- LinuxでのFFmpeg自動取得には `.tar.xz` を展開できる `tar` が必要
- 未取得のリソースの取得にはネットワークが必要。揃っていればオフラインで動作

## その他

[MIT License](LICENSE) / [変更履歴](CHANGELOG.md) / [開発・検証手順](AGENTS.md) / [内部構造と設計](DESIGN.md)
