# Speech と Media

DESIGN.md から分割した、音声・動画機能の設計詳細。

`UseSpeech()` / `UseMedia()` はセッションだけを作り、バイナリを取得しない。同じ `LocalLlm` ではセッションを再利用し、最初の options が使われる。

- Speech は STT と TTS を別々の `SemaphoreSlim` で遅延初期化する。STT は whisper-cli と ggml モデルを確保し、音声ファイルを渡して JSON をパースする。TTS は Piper にテキストを標準入力で渡し、WAV を返す。音声モデルは HuggingFace から取得する。Piper の voice は `PiperVoiceDownloader` でコミットを固定する。以後の main は複数文字の音素を使い、取得する piper が異常終了するため、piper と合わせて更新する。
- Media は初回の解析またはフレーム抽出で FFmpeg を確保する。`FFmpegFrameExtractor` が一時ディレクトリへの画像抽出を完了してから列挙し、`VideoSession` が各フレームを順番に解析する。`LocalLlm` が注入する `FrameAnalyzer` デリゲートを介して Vision API を呼び、Media 実装から `LocalLlm` への直接依存を避ける。抽出だけなら LLM 推論は不要。
- .NET バインディングの代わりに外部 CLI を使うため、追加機能を未使用なら関連バイナリ・モデル取得を避けられる。一方、利用可能な OS/アーキテクチャは外部アセットに制約される。

自動取得の対応はコードの定義に従い、Whisper が Windows x64、Piper が Windows x64 と Linux/macOS x64・arm64、FFmpeg が Windows x64 と Linux x64・arm64。Whisper/Piper は各プロジェクトの GitHub Releases、FFmpeg は BtbN/FFmpeg-Builds の latest を参照する。未対応環境では options にバイナリパスを指定する。
