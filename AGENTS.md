# AGENTS.md

このリポジトリで作業するエージェント向けの規約。システムの構造と設計判断は [DESIGN.md](DESIGN.md)、利用方法は [README.md](README.md) を参照する。

## 実装の配置と制約

- 共通 API と内部実装は `src/LlmChamber.Core/` に置き、各公開パッケージには UI 固有コードを置く。Core のソース取り込み方式を維持し、`bin` / `obj` を取り込まない。Core 自体は NuGet に公開しない。
- 画像超解像は Windows 専用の任意モジュール `src/LlmChamber.SuperResolution/` に置く。Core や他の 4 公開パッケージに推論ランタイム依存を追加しない。`LlmChamber.SuperResolution` として NuGet で公開する 5 つ目のパッケージで、LlmChamber 他プロジェクトへの参照は持たない。検証は `test/LlmChamber.SuperResolution.Tests/`。
- 共通コードは全公開パッケージでコンパイルされる。Core 単体の成功だけで検証を終えず、WPF・WinForms・Avalonia への影響を確認する。Core で必要な `System.IO` などは明示的に using する。
- `Directory.Build.props` の C# 12、nullable、警告をエラーとする設定に従う。公開 API の XML ドキュメントを保つ。
- 共通依存を変更するときは Core とソースを取り込む各 `.csproj` の参照も照合する。ライブラリ内部から独自にログを出力せず、失敗は例外として呼び出し元へ伝播する。
- ランタイム管理、HTTP、チャット、Speech/Media を変更するときは [DESIGN.md の不変条件](DESIGN.md#重要な不変条件と境界) と対応テストを確認する。

## ビルドと検証

- .NET 11 SDK（`global.json`）を使う。全体ビルドは Windows が必要。テストは Microsoft.Testing.Platform のため `dotnet run --project test/LlmChamber.Tests/LlmChamber.Tests.csproj`（超解像は `test/LlmChamber.SuperResolution.Tests/`）で起動する。
- コード変更では影響するテストを実行し、共通コードでは公開パッケージのビルドも確認する。
- ビルド・テストのコマンドや CI と同じ範囲の確認、テストの規約を扱う前に [docs/agents/build-and-test.md](docs/agents/build-and-test.md) を読む。実バイナリが要るテストの置き場所もここにある。
- パッケージ生成、`Verify-Packages.ps1`、NuGet 公開タグ、CI ワークフロー、`.github/LlmChamber.ci.slnf` を変更する前に [docs/agents/release-and-ci.md](docs/agents/release-and-ci.md) を読む。
- 文書だけの変更は、記載したパス・コマンド・挙動をコードと設定に照合し、リンクと差分を検証する。

## Avalonia UI

- AXAML を使用する。要素の出し分けは Style セレクターと `IsVisible` を使い、WPF の `Trigger` / `DataTrigger` / `Visibility.Collapsed` を持ち込まない。
- プロパティは `StyledProperty<T>` で定義する。

## 文書の責務

- AGENTS.md は作業規約・検証手順、DESIGN.md は現在の構造・責務・設計判断を記載する。設計の説明を命令ファイルに複製しない。
- README.md はライブラリ利用者向けの導入・API 利用・設定・制約を扱う。実装詳細は DESIGN.md または `docs/` へ参照を置く。
