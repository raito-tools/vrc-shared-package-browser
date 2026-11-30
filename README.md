# Shared Package Browser VPM Repository

ALCOM / VRChat Creator Companion (VCC) 向けの VPM リポジトリです。

## GitHub Pages 公開手順

1. GitHub 上に新規リポジトリを作成し、このリポジトリを push します。
2. GitHub リポジトリの **Settings > Pages > Build and deployment > Source** を **GitHub Actions** に変更します。
3. `main` ブランチへの push または **Actions > Deploy VPM Repository to GitHub Pages > Run workflow** を実行すると、`index.json` とパッケージ ZIP が自動ビルド・公開されます。

## ALCOM / VCC への追加方法

公開後の URL `https://<GitHubユーザー名>.github.io/<リポジトリ名>/index.json` を ALCOM / VCC のリポジトリ設定から追加してください。
公開ページ（`https://<GitHubユーザー名>.github.io/<リポジトリ名>/`）のボタンからもワンクリックで追加できます。
