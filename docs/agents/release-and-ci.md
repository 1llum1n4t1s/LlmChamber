# リリースと CI

AGENTS.md から参照する詳細手順。NuGet 公開、パッケージ検証、CI ワークフローの規約を扱う。正本は `.github/workflows/publish.yml` と `.github/workflows/dependency-validation.yml`。

## パッケージ生成と検証

- 5 公開プロジェクト（`LlmChamber`、`.Wpf`、`.Avalonia`、`.WinForms`、`.SuperResolution`）を Release でビルドし、それぞれ `--no-build` で pack する。手元の確認は次のとおり。

```powershell
dotnet pack LlmChamber.slnx -c Release -o artifacts
```

- 生成後はリポジトリルートから `./.github/scripts/Verify-Packages.ps1` を実行する。5 パッケージの ID・版・TFM の DLL（Wpf / WinForms は `net11.0-windows7.0`、SuperResolution は `net11.0-windows10.0.17763`、他は `net11.0`）・README・アイコンを検証する。SuperResolution は NOTICE.md も必須。出力先を変えたら `-PackageDirectory <出力先>` を指定する（既定は `artifacts`）。
- 版は `Directory.Build.props` の `<Version>` が正本。

## NuGet 公開

- main のコミットに付けた軽量タグ `vX.Y.Z` の push で `publish.yml` が起動する。release ブランチと GitHub Release は使わない。
- publish ジョブは先頭で、タグであること・厳密な `vX.Y.Z` 形・軽量タグが実行 commit を指すこと・既定ブランチの祖先であること・`<Version>` との一致を無条件に検査する。
- やり直しは `gh workflow run publish.yml --ref vX.Y.Z`。
- `Verify-Packages.ps1` は CI（`GITHUB_ACTIONS=true`）でタグと `v<版>` の一致も要求する。ローカルでは検査しない。

## 回帰テストの CI

- `dependency-validation.yml` が main への push・PR・手動実行で動く。`.github/LlmChamber.ci.slnf` を 1 回だけ restore / build し、テスト 2 本を `--no-build` で実行する。
- `publish.yml` も同じ手順の `test` ジョブを先に実行し、通った場合だけ `publish` ジョブ（`needs: test`）が pack・NuGet 公開へ進む。
- テスト対象のプロジェクトを増減したら、slnf と両 workflow を揃える。
