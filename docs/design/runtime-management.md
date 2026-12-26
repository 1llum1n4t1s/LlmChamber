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

- ダウンローダーは一意な一時アーカイブと展開先を使い、必要なアーカイブをすべて展開し終えてから配備し、マーカーを記録する（取得の失敗・キャンセルでは既存の配備に触れない）。配備はファイル単位のコピー・上書きで、ディレクトリ全体のトランザクションではない。本体の配備では、実行ファイルが使用中なら取得前（配備の直前にも再確認）に既存に触れず失敗させ、マーカーを先に消してから `lib/ollama` を入れ替える。途中で失敗した配備は次回に取り直す。
- Windows の `CpuOnly` は `HttpRangeStream` で zip の目次を先に読み、`lib/ollama/cuda_*` を除いたエントリだけを HTTP Range で取得する（約1.8GB のうち約38MB）。配布元のストレージは末尾指定（`bytes=-N`）を受け付けないため、`bytes=0-0` で全長を調べてから範囲を指定する。サーバーが Range に応じなければ全体を取得する。Linux の `.tar.zst` は順次形式で選択取得できず、macOS は CUDA を含まないため、どちらも全体を取得する。
- x64 の Windows/Linux の ROCm は CUDA を除いた本体（Linux は通常アセット）に ROCm 追加アセットを重ねて配備する。配布物の無い arm64 と macOS は通常アセットを使う。Linux の `.tar.zst` は .NET の `ZstandardStream` と `TarFile` で展開し、`bin` と並ぶ `lib` を `runtime/lib` へ置く。
- `Auto` は Windows では GPU を調べず `CpuOnly` を選ぶ。Ollama の Vulkan バックエンドで各社の専用 GPU を使えるため、初回取得の小ささを優先し、CUDA / ROCm の性能が要る利用者には明示指定を求める。
- Windows 以外の GPU 判定は Linux の `lspci`（専用 GPU を優先）、macOS の `sysctl`。GPU が正常に0件と判定されたときだけ `CpuOnly` を選び、検出コマンドの起動失敗・異常終了・タイムアウトは `RuntimeInstallException` として伝播する。NPU 用の推論経路はない。
- `CpuOnly` と `Full` は同じ通常アセットを参照し、CPU 専用の別配布物や GPU 無効化設定は意味しない。`CpuOnly` の内容は `Full` / `Rocm` にも含まれるため、`CpuOnly` の要求は版だけで取得済みと判定する。

## 設定の意味

- `AutoDownloadRuntime=false` はキャッシュのバイナリ・版・バリアントを確認し、不一致なら例外とする（`CpuOnly` は版だけを見る）。
- `AutoPullModel=false` は初期化時の自動取得だけを抑止し、明示的な `EnsureModelAsync` は禁止しない。
- `RuntimeManager.GetRuntimeVersionAsync()` は稼働中の API を優先し、停止中または API の通常エラー時はキャッシュの `.version` を読む（未取得なら null）。API の `OperationCanceledException` はフォールバックせず伝播する。`HttpClient.Timeout` の時間切れはキャンセルではなく通信の失敗として扱う。
