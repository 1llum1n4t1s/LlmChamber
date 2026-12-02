# ランタイム管理と推論フロー

DESIGN.md から分割した、Ollama ランタイムの確保から推論までの詳細。

## 初期化から推論まで

1. `LlmChamberFactory.Create()` または `ServiceCollectionExtensions.AddLlmChamber()` が `ILocalLlm` の実装 `src/LlmChamber.Core/Internal/LocalLlm.cs` と管理コンポーネントを組み立てる。
2. 明示的な `InitializeAsync()` または最初の推論・チャット送信で、`RuntimeManager` がランタイムを確保する。`OllamaDownloader` は `PlatformInfo` と `GpuDetector` に従って GitHub Releases のアセットを選択する。
3. `OllamaProcessManager` が空きポートで `ollama serve` を起動し、ヘルスチェック後に `OllamaApiClient` の接続先を設定する。自動 pull が有効なら既定モデルを確認・取得する。
4. `OllamaApiClient` が generate / chat / embed とモデル管理 API を呼ぶ。`src/LlmChamber.Core/Internal/Api/OllamaJsonContext.cs` の System.Text.Json source generator を使い、ストリーミングの NDJSON は `NdjsonStreamReader` が非同期列挙へ変換する。画像は Base64 の `images` フィールドで渡すため、Vision 用の別ランタイムは不要。
5. `ChatSession` はシステムプロンプトと会話履歴を管理する。モデルのプリセット ID と Ollama タグの解決、既定推論パラメーターは `OllamaModels` が担当し、プリセットの一覧・数値の正本は同クラス。

`IRuntimeManager` はランタイム確保、モデル一覧・取得・削除、キャッシュ容量とバージョンを提供する。モデル操作は必要に応じてプロセスを起動するため、`LocalLlm.InitializeAsync()` とは独立して利用できる。

## ダウンローダーと GPU 判定

- ダウンローダーは一意な一時アーカイブと展開先を使い、配備後にマーカーを記録する。配備はファイル単位のコピー・上書きで、ディレクトリ全体のトランザクションではない。
- Windows/Linux の ROCm は Full 本体を配備後、ROCm 追加アセットを重ねる。macOS は共通アセットを使う。Linux の `.tar.zst` 展開は外部 `tar` コマンドを使う。
- GPU 判定は Windows の PowerShell CIM、Linux の `lspci`、macOS の `sysctl`。GPU が正常に0件と判定されたときだけ `CpuOnly` を選び、検出コマンドの起動失敗・異常終了・タイムアウトは例外として伝播する。NPU 情報も検出するが専用の推論経路はない。
- `CpuOnly` と `Full` は同じ通常アセットを選び、CPU 専用の別配布物や GPU 無効化設定は意味しない。

## 設定の意味

- `AutoDownloadRuntime=false` はキャッシュのバイナリ・版・バリアントを確認し、不一致なら例外とする。
- `AutoPullModel=false` は初期化時の自動取得だけを抑止し、明示的な `EnsureModelAsync` は禁止しない。
- `RuntimeManager.GetRuntimeVersionAsync()` は稼働中の API を優先し、停止中または API の通常エラー時はキャッシュの `.version` を読む（未取得なら null）。API の `OperationCanceledException` はフォールバックせず伝播する。
