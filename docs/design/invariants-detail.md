# 不変条件の詳細

DESIGN.md の「重要な不変条件と境界」の根拠と補足。

## HttpClient と所有権

- ダウンロード用と Ollama API 用の `HttpClient` は、通信設定と所有権を独立させるため別インスタンス。
- API の接続先は `OllamaApiClient` が保持して絶対 URI へ解決する。送信後に変更できない `HttpClient.BaseAddress` へは書き込まないため、ランタイム再起動後のポート変更にも追従できる。
- DI のキーは `LlmChamberHttpClients.Downloader` / `.Api` で、事前登録されたクライアントを `TryAddKeyedSingleton` により維持する。Speech/Media は Downloader を再利用する。
- Factory が生成した両 HttpClient は `LocalLlm` が所有し、破棄時に解放する。DI 経由のクライアントは破棄しない。`LocalLlm` は作成した Speech/Media セッションと Ollama プロセスも停止・破棄する。
- 標準 HttpClient の Timeout は無制限でキャンセルを伝播する。非ストリーミング推論は API クライアントのリンクされた CancellationTokenSource で最大30分に制限し、超過は `OllamaApiException` とする。
- ローカルの Ollama への通信（API・ヘルスチェック）はシステムのプロキシを通さない。
- API の接続失敗・途中切断・応答の解析失敗と、`done` の通知なしに終わったストリーミングは `OllamaApiException` にする。呼び出し元のキャンセルは変換しない。

## プロセスと初期化

初期化とプロセス起動はそれぞれセマフォで制御する。初期化済みでもプロセスが停止していれば再起動する。起動失敗時や破棄時は管理対象プロセスの終了を試みる。Windows では `ProcessStartInfo.KillOnParentExit` により、アプリが強制終了したときも OS が Ollama を推論プロセスごと終了させる。Linux の同機能は直接の子だけを即死させ、推論プロセスが残るため Ollama には使わず、音声・動画の外部コマンドだけに使う。`IsRunning` はヘルスチェックに通った後だけ true になる。起動待ちの間に破棄されたら `ObjectDisposedException`、停止されたら `ProcessStartException` とする。

ランタイムの確保は `RuntimeManager` のセマフォで直列化する（プロセス間は対象外）。Speech / Media / 超解像は、破棄時に実行中のダウンロードと処理を中断する。

## チャット履歴

失敗・キャンセル・ストリーム列挙の途中終了では、その送信が追加したユーザーメッセージだけをロールバックし、完走時だけ応答を履歴へ確定する。`ClearHistory` と履歴上限処理ではシステムメッセージを保持する。応答待ちの間に `ClearHistory` された送信の応答は履歴へ加えない。履歴操作の lock は送信全体を直列化するものではない。

## ログと例外

- ライブラリはロガーに依存せず、標準出力や独自ログを生成しない。進捗は `IProgress<DownloadProgress>` とイベントで通知し、失敗は後始末の上で例外として伝播する。
- `UnsupportedPlatformException` は `PlatformNotSupportedException` 派生で、OS 非対応を標準例外で捕捉できる。他のライブラリ例外は `LlmChamberException` 系。

## 検証

`test/LlmChamber.Tests/` の LazyInitialization、ChatSession、Vision、Speech、Media、OllamaDownloader、PlatformInfo、Adversarial 系テストなどで検証する。
