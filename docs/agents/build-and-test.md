# ビルドとテストの手順

AGENTS.md から参照する詳細手順。ビルド・テストの実行方法と、テストの置き場所・書き方の規約を扱う。

## 前提

- .NET SDK は `global.json` が 11.0.101（`rollForward: latestFeature`）を指定する。
- `global.json` は Microsoft.Testing.Platform を選択している。`OutputType=Exe` の xUnit v3 テストプロジェクト（`test/LlmChamber.Tests/`、`test/LlmChamber.SuperResolution.Tests/`）を `dotnet run` で起動する。`dotnet test` の既定動作には頼らない。
- `LlmChamber.slnx` は WPF・WinForms・Avalonia・Console のサンプルと Windows 専用の画像超解像モジュールを含むため、全体ビルドには Windows が必要。
- 公開パッケージの TFM は DESIGN.md を参照する。

## コマンド

```powershell
# ソリューション全体
dotnet build LlmChamber.slnx

# ユニットテスト（net11.0）
dotnet run --project test/LlmChamber.Tests/LlmChamber.Tests.csproj

# 対象を絞った確認
dotnet run --project test/LlmChamber.Tests/LlmChamber.Tests.csproj -- -class LlmChamber.Tests.OllamaModelsTests

# 画像超解像モジュール
dotnet run --project test/LlmChamber.SuperResolution.Tests/LlmChamber.SuperResolution.Tests.csproj
```

CI と同じ範囲を確認するときは `.github/LlmChamber.ci.slnf` を使う（公開 5 パッケージ・2 つのテスト）。

```powershell
dotnet restore .github/LlmChamber.ci.slnf
dotnet build .github/LlmChamber.ci.slnf -c Release --no-restore
dotnet run --no-build --project test/LlmChamber.Tests/LlmChamber.Tests.csproj -c Release
dotnet run --no-build --project test/LlmChamber.SuperResolution.Tests/LlmChamber.SuperResolution.Tests.csproj -c Release
```

## 検証の方針

- コード変更では影響するテストを実行し、共通コードでは公開パッケージのビルドも確認する。
- 全体ビルドが環境要件でできない場合は、対象 `.csproj` を個別にビルドして未検証範囲を明示する。

## テストの規約

- テストは xUnit v3 と NSubstitute。`test/LlmChamber.Tests/` は Core を ProjectReference し、`InternalsVisibleTo` で内部型を検証する。
- 遅延初期化、HTTP 応答、ダウンロード先選択は、既存のハンドラーや fixture に沿って検証する。
- 実行ファイルを起動するテストで一時ディレクトリを削除するときは、`IOException` に加えて `UnauthorizedAccessException` も再試行の対象にする。終了処理中の実行ファイルは削除がアクセス拒否になることがあり、後片付けでテストが失敗するため。
- 実バイナリやネットワークを必要とするテストは `test/LlmChamber.IntegrationTests/` に置き、`[Trait("Category", "Integration")]` で区別する。現状このプロジェクトにはテスト実装がないため、実行成功を実接続の検証と扱わない。
