# 保存先とプロセス境界

DESIGN.md から分割した、キャッシュ・一時領域・接続先の一覧。

既定キャッシュはユーザープロファイル配下の `.llmchamber` で、`CacheDirectory` で変更できる。グローバルへのインストールは行わないが、既定キャッシュは実行ファイル隣接でもアプリごとに一意でもない。

| 保存先・接続 | 内容 |
| --- | --- |
| `CacheDirectory/runtime`、直下の `.version` | Ollama バイナリと `version:variant` マーカー |
| `CacheDirectory/models` | 子プロセスの `OLLAMA_MODELS`。`SharedModelDirectory` 指定時はその場所を使用 |
| `CacheDirectory/speech` | Whisper/Piper バイナリ、モデル、音声リソース。明示パスでの差し替えも可能 |
| `CacheDirectory/media` | FFmpeg バイナリ |
| OS 一時ディレクトリ | 音声入出力や抽出フレーム。処理の終了時に削除を試みる |
| `localhost` の空きポート | 専用 Ollama サーバー。`OLLAMA_HOST` は子プロセスの環境変数として設定 |
