# 画像超解像モジュール

DESIGN.md から分割した、`src/LlmChamber.SuperResolution/` の設計詳細。

- 対象は Windows 専用（`net11.0-windows10.0.17763.0`）。Ollama や既存 Core には依存せず、既存の 4 公開パッケージへ推論ランタイム依存を持ち込まない。`LlmChamber.SuperResolution` として NuGet へ公開し（5 つ目のパッケージ）、利用側は PackageReference で導入する。モデルの出典を示す NOTICE.md を同梱する。
- `SuperResolutionSession` は直線アルファの RGBA32 を受け、Real-ESRGAN / Real-HAT-GAN の ONNX モデルで縦横4倍の RGBA32 を返す。推論は `Microsoft.ML.OnnxRuntime.DirectML` を使う。
- 既定では DirectML を優先し、初期化が `OnnxRuntimeException` で失敗した場合は CPU で初期化し直す。`PreferGpu=false` なら最初から CPU。CPU での初期化失敗やそれ以外の例外は呼び出し元へ伝播する。
- モデルは指定された `CacheDirectory` に初回取得し、固定 revision・サイズ・SHA-256 を確認してから使う。同一保存先の取得とセッション内の推論は直列化し、キャンセルは取得とタイル推論へ伝える。`Dispose` は実行中の処理を中断して `ObjectDisposedException` で終わらせ、完了を待たずに戻る（実行資源は処理の終了時に解放する）。
- RGB はタイル周辺の重複を付けて推論し、アルファは独立した双線形補間で保持する。
- 画像ファイルのデコード、Exif の向き、ファイルへの保存、上書き回避は呼び出し側の責務。
- 検証は `test/LlmChamber.SuperResolution.Tests/` を使う。
