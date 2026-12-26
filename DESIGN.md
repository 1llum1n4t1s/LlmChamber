# DESIGN.md

## 目的と構成

LlmChamber は .NET アプリからローカル LLM を利用するライブラリ。Ollama の取得、専用プロセスの起動、モデル pull、HTTP 推論を管理し、テキスト・画像・音声・動画を C# API で扱う。利用方法は [README.md](README.md)、作業規約は [AGENTS.md](AGENTS.md) を参照する。SDK は `global.json` の 11.0.101。

| 構成 | 責務と境界 |
| --- | --- |
| `src/LlmChamber.Core/` | 公開 API、Ollama 管理、Speech/Media の共通実装。`net11.0`、`IsPackable=false` |
| `src/LlmChamber/` | ヘッドレス向け公開パッケージ（`net11.0`） |
| `src/LlmChamber.Wpf/`、`src/LlmChamber.WinForms/` | Windows UI（`net11.0-windows`） |
| `src/LlmChamber.Avalonia/` | Avalonia 12.2.2 のコントロール（`net11.0`） |
| `src/LlmChamber.SuperResolution/` | Windows 専用の任意モジュール。`LlmChamber.SuperResolution` として NuGet 公開 |
| `samples/`、`test/` | 利用例、ユニット・統合テスト |

4 公開パッケージは Core の `.cs` を `Compile Include` で直接取り込み、Core パッケージへの依存を公開しない。共通コードの変更は全公開プロジェクトのコンパイルに影響する。

## データフロー

`LlmChamberFactory` または DI が `LocalLlm` を組み立て、初期化または最初の推論で `RuntimeManager` が Ollama を確保し、`OllamaProcessManager` が空きポートで起動、`OllamaApiClient` が HTTP で generate / chat / embed を呼ぶ。`ChatSession` は履歴を管理する。

- [runtime-management.md](docs/design/runtime-management.md): 初期化から推論までの経路、アセット選択、GPU 判定、設定の意味。
- [storage-layout.md](docs/design/storage-layout.md): キャッシュ・一時領域・接続先の一覧。
- [speech-media.md](docs/design/speech-media.md): 外部 CLI による音声・動画機能と自動取得の対応環境。
- [super-resolution.md](docs/design/super-resolution.md): 画像超解像モジュールの責務と DirectML/CPU の扱い。

## 重要な不変条件と境界

- ダウンロード用と API 用の `HttpClient` は別インスタンス。API の接続先は `OllamaApiClient` が保持し、`LocalLlm` は自分が作った資源だけを破棄する。
- ライブラリはロガーに依存せず、失敗は後始末の上で例外として伝播する。キャンセルを成功扱いにしない。
- 初期化とプロセス起動はセマフォで制御し、停止したプロセスは再起動する。
- チャットの失敗・キャンセル時はユーザーメッセージをロールバックし、完走時だけ履歴へ確定する。
- `AutoDownloadRuntime=false` は不一致で例外、`AutoPullModel=false` は初期化時の自動取得だけを抑止する。
- `UnsupportedPlatformException` は `PlatformNotSupportedException` 派生。

根拠と補足は [invariants-detail.md](docs/design/invariants-detail.md) を参照する。

## 採用した設計判断

- Windows の既定は CUDA を除いた軽量構成とし、初回取得の小ささを CUDA / ROCm の性能より優先する。
- 外部 CLI（Whisper・Piper・FFmpeg）を使い、未使用機能のバイナリ取得を避ける。
- 画像は Base64 で渡し、Vision 用の別ランタイムを持たない。
- 超解像は公開パッケージへ推論依存を持ち込まないため分離する。
