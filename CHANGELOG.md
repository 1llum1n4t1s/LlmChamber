# 変更履歴

Git のバージョン記録・コミット差分と既存の変更履歴をもとに、確認できた版ごとの変更点をまとめています。「Git 記録日」は公開日ではありません。番号の欠番だけから未確認のリリースは補っていません。

## 未リリース

## [1.1.0] — 2026-12-26

- 既定で取得する Ollama を 0.40.19 から 0.40.26 に更新。
- `LlmChamber.Avalonia` が参照する Avalonia を 12.2.1 から 12.2.2 に更新。
- Windows の既定（`RuntimeVariant.Auto`）と `CpuOnly` で取得する Ollama 本体を、CUDA を除いた部分だけの取得に変更（x64 で約1.8GB → 約38MB）。対応する専用 GPU は Vulkan で使われる。**NVIDIA で CUDA を使う場合は `RuntimeVariant.Full`、AMD で ROCm を使う場合は `Rocm` の指定が必要。** 同じ版を取得済みの場合はそのまま使う。
- `Rocm` の取得で不要な CUDA を含めないよう変更し（Windows x64）、Linux では `lib` の GPU ライブラリが配備されない問題を修正。Linux の `.tar.zst` の展開に外部の `tar` を不要にした。
- ランタイムの更新時に旧版のライブラリが残る問題、使用中・途中失敗の配備が完了済みと扱われる問題、同時初期化で二重に取得する問題を修正。
- Ollama への通信失敗・途中で切れた応答・30分の上限超過を `OllamaApiException`、実行ファイルの起動失敗を `ProcessStartException`、GPU 検出の失敗を `RuntimeInstallException` として通知するよう統一。途中で切れた応答を正常終了として扱わない。
- 利用者が渡した `HttpClient` の時間切れをキャンセルとして扱わず、失敗として通知するよう修正。
- ローカルの Ollama への通信がシステムのプロキシを経由する問題を修正。
- 並行送信の失敗や `ClearHistory` と重なった応答で、チャット履歴が食い違う問題を修正。
- 音声・動画・超解像のセッションを処理中に破棄したとき、実行中の処理を中断するよう修正。外部コマンドの失敗を各機能の例外で通知し、相対パスの基準がずれる問題を修正。
- 音声合成（Piper）が、配布元の音声モデルの更新により既定の音声を含む多くの音声で異常終了する問題を修正（取得する音声モデルの版を固定）。**1.0.12 以前で取得した音声が失敗する場合は、`CacheDirectory/speech/voices`（`PiperVoicesDirectory` を指定している場合はそこ）の該当する `.onnx` と `.onnx.json` を削除すると取り直す。**
- 空のテキストの音声合成を `ArgumentException` にし、出力先に書き込めないときに既存のファイルのまま成功扱いになる問題を修正。
- 音声モデルの片方のファイルだけがキャッシュに残っている場合に、両方を取り直すよう修正。
- Windows でアプリが強制終了したときに、Ollama が残る問題を修正（Linux・macOS の Ollama は対象外）。
- 一時ファイルの削除に失敗しても、取得・配備の結果を失敗にしないよう修正。
- 動画のフレーム間隔に無効な値を渡したとき `ArgumentOutOfRangeException` にし、小さい動画を拡大しないよう変更。
- WinForms のチャットパネルを応答中に閉じたときの例外と、進捗パネルの色が戻らない問題を修正。

## [1.0.12] — 2026-12-03

- 画像超解像モジュールを `LlmChamber.SuperResolution` として NuGet で公開開始（Windows専用。ProjectReference なしで PackageReference から利用できます。モデルの出典を示す NOTICE.md も同梱）。

## [1.0.11] — 2026-12-03

- 既定で取得する Ollama を 0.40.13 から 0.40.19 に更新。

## [1.0.10] — 2026-12-03

- Ollama の実行ファイルを起動できなかった後に、稼働状態の確認や再起動が例外になる問題を修正。
- 画像超解像モジュールで、高さが 0 以下のときの例外の引数名が `width` になっていた問題を修正（`height` を報告）。
- `LlmChamber.Avalonia` が参照する Avalonia を 12.1.4 から 12.2.1 に更新。

## [1.0.9] — 2026-11-18

- 利用者に見える変更はありません。配信の起動を release ブランチの push から、main のコミットに付けた版タグ（v1.0.9）の push へ変更しました（ライブラリの動作に変更なし）。

## [1.0.8] — 2026-11-18

- 対応ターゲットを .NET 11（`net11.0` / `net11.0-windows`）に移行。`net8.0` / `net10.0` 向けの成果物は含まれなくなるため、利用側も .NET 11 へ更新が必要。
- `Microsoft.Extensions.DependencyInjection.Abstractions` と `Microsoft.Extensions.Options` は .NET 11 の共有フレームワークを使うため、パッケージの明示依存から外した。

## [1.0.7] — 2026-11-01

- Windows向けの任意の画像超解像モジュールに Real-HAT-GAN Sharper を追加（ProjectReference専用、NuGet未公開）。
- WinForms のチャット表示で、発言者名の太字フォントを解放するよう修正。
- `AutoPullModel=false` は初期化時の自動取得を省略する設定であることをAPIドキュメントに明記。

## [1.0.6] — 2026-10-30

- MAUI パッケージとサンプルの提供を終了し、WPF・WinForms・Avalonia とヘッドレスの4パッケージ構成へ整理。
- 送信中の接続切替で旧応答が混入する問題、再接続・終了時のリソース解放、Piper のキャンセル処理、Avalonia の待機表示を修正。
- Ollama を 0.40.13、Microsoft.Extensions を 10.0.14 に更新。
- Windows向け画像超解像を任意の ProjectReference モジュールとして追加（NuGet未公開）。


## [1.0.5] — 2026-09-19

- SuperLightLogger 依存とライブラリ内部の独自ログ出力を削除し、失敗を呼び出し元へ例外として伝播するように変更。
- Ollama API の接続先切り替え、HTTP エラー、ストリーミング中のエラー通知を、再初期化後も呼び出し元へ一貫して伝播するように修正。
- Speech・Media の自動ダウンロード無効化、Piper 音声名の保存先検証、Linux 展開処理のキャンセル、MAUI の多重送信を堅牢化。

## [1.0.4] — 2026-09-12

- Qwen 3.5 2B プリセットの取得タグを修正し、モデルをダウンロードできるようにした。
- 自動取得する Ollama を 0.34.0、whisper.cpp を 1.9.2 に更新。
- Factory で作成したインスタンスの破棄時に、API 通信用の HttpClient も解放するよう修正。
- ランタイムのバージョン取得中のキャンセルが、版不明として処理される問題を修正。

## [1.0.3] — Git 記録日: 2026-05-24

- Ollama の画像入力に対応し、音声と動画のセッション API を追加。必要になった時点で初期化する方式に変更。
- 依存ライブラリとエラー処理を更新。

出典: [版の記録](https://github.com/1llum1n4t1s/LlmChamber/commit/422a8031d655dfc3afa15598b21bd359709a5fa4) / [変更差分](https://github.com/1llum1n4t1s/LlmChamber/compare/5c2630052a354e7d0c7e39382a1e58466805b1ef...422a8031d655dfc3afa15598b21bd359709a5fa4)。

## [1.0.2] — Git 記録日: 2026-04-16

- SuperLightLoggerへの移行、パフォーマンス改善、コード品質向上
- ROCm 2段階DL修正・HttpClient Keyed Services化・例外階層改善

出典: [版の記録](https://github.com/1llum1n4t1s/LlmChamber/commit/5c2630052a354e7d0c7e39382a1e58466805b1ef) / [変更差分](https://github.com/1llum1n4t1s/LlmChamber/compare/ad42d06f39731b802728ead934d7ebf62d638a57...5c2630052a354e7d0c7e39382a1e58466805b1ef)。

## [1.0.0] — Git 記録日: 2026-04-08

- LlmChamber v1.0.0 — Ollama内蔵ローカルLLMライブラリの全実装

出典: [版の記録](https://github.com/1llum1n4t1s/LlmChamber/commit/ad42d06f39731b802728ead934d7ebf62d638a57)。
