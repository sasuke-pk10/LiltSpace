# Privacy Policy / プライバシーポリシー

**Application:** LiltSpace  
**Publisher / Maintainer:** sasuke-pk10  
**Repository:** https://github.com/sasuke-pk10/LiltSpace  
**Last Updated:** 2026-12-14

---

## English

### 1. Overview
LiltSpace is a free, open-source virtual workspace utility for Windows 10 and Windows 11. We respect your privacy and designed LiltSpace to operate locally on your device without collecting personal information.

### 2. Data Collection
**LiltSpace does NOT collect, store on external servers, sell, or share any personal data, telemetry, analytics, crash reports, keyboard input, mouse activity, window titles, or screen contents.**

### 3. Network Communication (Optional Auto-Update Check)
LiltSpace does not transfer any information to networked systems except when checking for and downloading official application updates from GitHub Releases:

- **Endpoints contacted:** Official GitHub hosts only (`api.github.com`, `github.com`, `objects.githubusercontent.com`, `release-assets.githubusercontent.com`, `github-releases.githubusercontent.com`) for the repository `sasuke-pk10/LiltSpace`.
- **Data sent:** Standard HTTPS request headers and a minimal `User-Agent` header containing only the app name and version (e.g., `LiltSpace/0.1.0`). No personal identifiers, hardware IDs, or user data are transmitted.
- **Integrity verification:** Downloaded MSI installers are verified against their published SHA-256 checksum before being offered to the user.
- **Opt-out / Offline mode:** Automatic update checks can be completely disabled by setting `"auto_update": { "enabled": false }` in `%LOCALAPPDATA%\LiltSpace\settings.json`. When running in portable mode outside the standard MSI install directory, automatic background MSI staging is disabled.

### 4. Local Data Storage
LiltSpace stores its own operational files solely on your local machine under `%LOCALAPPDATA%\LiltSpace\`:

- `settings.json` — User preferences (hotkeys, theme, monitor mode, hide mode, auto-update toggle)
- `session-layout.json` — Optional workspace layout snapshot for restoring spaces across restarts
- `recovery-session*.json` — Temporary crash-recovery journal used exclusively to restore hidden windows if the app terminates unexpectedly
- `log.txt` — Local diagnostic log (rotated at 1 MB; never uploaded automatically)
- `app.ico` / `app-<theme>.ico` — Locally generated theme icons
- `updates/` — Temporary cache for SHA-256-verified update installers

You may delete `%LOCALAPPDATA%\LiltSpace\` at any time to remove all locally stored settings and logs.

### 5. Use of Windows System APIs
To provide per-monitor virtual spaces, smooth slide transitions, taskbar click-to-follow, and Spaces Overview, LiltSpace uses standard Windows desktop APIs strictly in-memory on your local device:

- **Window management APIs (`WinEventHook`, DWM, User32):** Used solely to organize and switch windows across virtual spaces.
- **Low-level mouse hook (`WH_MOUSE_LL`):** Used solely to detect clicks on the Windows taskbar so LiltSpace can switch smoothly to the clicked window's space. Mouse coordinates and click events are never recorded, logged as user history, or transmitted.
- **Screen / DWM thumbnails:** Used solely in memory to render slide transition frames and live previews inside Spaces Overview. Captures are never written to disk or sent over the network.

### 6. Changes to This Policy
If this policy is updated, the revised version and effective date will be published at this URL in the official repository.

### 7. Contact
For privacy questions or inquiries, please open an issue at:  
https://github.com/sasuke-pk10/LiltSpace/issues

---

## 日本語

### 1. 概要
LiltSpace は、Windows 10 / 11 向けの無料・オープンソース仮想スペース管理アプリです。ユーザーのプライバシーを尊重し、個人情報を外部収集しないローカル完結型の設計としています。

### 2. 個人情報の収集について
**LiltSpace は、個人情報・テレメトリ・利用統計・クラッシュレポート・キー入力・マウス操作履歴・ウィンドウタイトル・画面内容を外部サーバーへ収集・保存・送信・第三者提供することは一切ありません。**

### 3. ネットワーク通信について（任意・自動更新チェックのみ）
LiltSpace が外部ネットワークへ通信するのは、公式 GitHub Releases からの新バージョン確認および更新インストーラの取得のみです。

- **通信先:** 公式リポジトリ（`sasuke-pk10/LiltSpace`）に関する GitHub 公式ホストのみ（`api.github.com` / `github.com` / `objects.githubusercontent.com` / `release-assets.githubusercontent.com` / `github-releases.githubusercontent.com`）
- **送信内容:** 標準的な HTTPS リクエストと、アプリ名・バージョン番号のみの `User-Agent`（例: `LiltSpace/0.1.0`）。端末固有 ID や個人情報は一切送信しません。
- **改ざん検証:** 取得した MSI インストーラは公開されている SHA-256 ハッシュと照合し、一致した場合のみユーザーへ更新を案内します。
- **無効化（オプトアウト）:** `%LOCALAPPDATA%\LiltSpace\settings.json` にて `"auto_update": { "enabled": false }` を設定することで、自動更新通信を完全に無効化できます。なお、MSI インストール先以外からポータブル実行した場合はバックグラウンドでの自動更新準備を行いません。

### 4. ローカル保存データについて
LiltSpace が作成する設定・一時ファイルはすべてユーザー端末内の `%LOCALAPPDATA%\LiltSpace\` にのみ保存されます。

- `settings.json` — ショートカットキー、テーマ、動作設定
- `session-layout.json` — 再起動時のスペース構成復元用スナップショット
- `recovery-session*.json` — 異常終了時に非表示ウィンドウを確実に復元するための先書きジャーナル
- `log.txt` — ローカル動作ログ（1 MB で自動ローテーション。自動送信は行いません）
- `app.ico` / `app-<theme>.ico` — テーマ連動アイコン
- `updates/` — SHA-256 検証済みの更新 MSI 一時保存先

これらのファイルは `%LOCALAPPDATA%\LiltSpace\` フォルダを削除することでいつでも完全に消去できます。

### 5. Windows システム API の利用目的
LiltSpace は、モニター独立仮想スペース・スペース一覧・タスクバークリック追従を実現するため、以下の Windows API をローカル端末のメモリ内でのみ使用します。

- **ウィンドウ管理 API（`WinEventHook` / DWM / User32）:** 仮想スペースごとのウィンドウ表示・退避・復元のためにのみ使用します。
- **低レベルマウスフック（`WH_MOUSE_LL`）:** タスクバー上のクリックを検知して該当スペースへ滑らかに追従するためにのみ使用します。操作履歴の記録や外部送信は一切行いません。
- **画面キャプチャ / DWM サムネイル:** スライド遷移アニメーションおよびスペース一覧のライブプレビュー表示のためメモリ内でのみ使用し、ファイル保存や外部送信は行いません。

### 6. 本ポリシーの変更
本ポリシーを変更する場合は、本ページの更新および最終更新日の改定をもって公表します。

### 7. お問い合わせ
プライバシーに関するお問い合わせは以下よりご連絡ください：  
https://github.com/sasuke-pk10/LiltSpace/issues
