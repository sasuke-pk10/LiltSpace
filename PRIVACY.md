# Privacy Policy / プライバシーポリシー

**Application:** LiltSpace  
**Publisher / Maintainer:** sasuke-pk10  
**Repository:** https://github.com/sasuke-pk10/LiltSpace  
**Last Updated:** 2026-12-27

---

## English

### 1. Overview
LiltSpace is a free virtual workspace utility for Windows 10 and Windows 11. We respect your privacy and designed LiltSpace to operate locally on your device without collecting personal information.

### 2. Data Collection
**LiltSpace does NOT collect, store on external servers, sell, or share any personal data, telemetry, analytics, crash reports, keyboard input, mouse activity, window titles, or screen contents.**

### 3. Network Communication (Optional Auto-Update Check)
LiltSpace does not transfer any information to networked systems except when checking for and downloading official application updates. How this happens depends on how LiltSpace was installed.

**Microsoft Store (MSIX) version:** LiltSpace only asks Windows, through the official Microsoft Store API (`Windows.Services.Store.StoreContext`), whether an update for LiltSpace is available, and asks Windows to download and install it. All communication is performed by Windows and the Microsoft Store under Microsoft's own privacy terms; LiltSpace itself contacts no other server, does not use GitHub Releases, and sends no data of its own. The download and installation are carried out by the Microsoft Store, and the app restarts only after you press "Update and restart".

**MSI version (GitHub Releases):**

- **Endpoints contacted:** Official GitHub hosts only (`api.github.com`, `github.com`, `objects.githubusercontent.com`, `release-assets.githubusercontent.com`, `github-releases.githubusercontent.com`) for the repository `sasuke-pk10/LiltSpace`.
- **Data sent:** Standard HTTPS request headers and a minimal `User-Agent` header containing only the app name and version (e.g., `LiltSpace/0.1.0`). No personal identifiers, hardware IDs, or user data are transmitted.
- **Integrity verification:** Downloaded MSI installers are verified against their published SHA-256 checksum before being offered to the user.

**Portable version** (run outside the standard MSI install directory): LiltSpace never checks for or downloads updates and makes no network connections.

**Opt-out (all versions):** LiltSpace's own automatic update checks can be turned off with the "Check for updates automatically" switch in the Settings window, or by setting `"auto_update": { "enabled": false }` in `%LOCALAPPDATA%\LiltSpace\settings.json`. LiltSpace then checks only when you choose "Check for updates" yourself. For the Microsoft Store version, the Microsoft Store may still update the app on its own according to your Microsoft Store settings ("App updates"), independently of LiltSpace.

### 4. Local Data Storage
LiltSpace stores its own operational files solely on your local machine under `%LOCALAPPDATA%\LiltSpace\`:

- `settings.json` — User preferences (hotkeys, theme, monitor mode, hide mode, auto-update toggle)
- `session-layout.json` — Optional workspace layout snapshot for restoring spaces across restarts
- `recovery-session*.json` — Temporary crash-recovery journal used exclusively to restore hidden windows if the app terminates unexpectedly
- `log.txt` — Local diagnostic log (rotated at 1 MB; never uploaded automatically)
- `app.ico` / `app-<theme>.ico` — Locally generated theme icons
- `updates/` — Temporary cache for SHA-256-verified update installers (MSI version only)

You may delete `%LOCALAPPDATA%\LiltSpace\` at any time to remove all locally stored settings and logs.

### 5. Use of Windows System APIs
To provide per-monitor virtual spaces, smooth slide transitions, taskbar click-to-follow, and Spaces Overview, LiltSpace uses standard Windows desktop APIs strictly in-memory on your local device:

- **Window management APIs (`WinEventHook`, DWM, User32):** Used solely to organize and switch windows across virtual spaces.
- **Low-level mouse hook (`WH_MOUSE_LL`):** Used solely to detect clicks on the Windows taskbar so LiltSpace can switch smoothly to the clicked window's space. Mouse coordinates and click events are never recorded, logged as user history, or transmitted.
- **Touchpad input (Raw Input):** Read only while "Touchpad swipe" is turned on in the Settings window (off by default), and used solely to move the screen with your fingers. Finger positions are never recorded or transmitted.
- **Key state (`GetAsyncKeyState`):** Used for two purposes only: (1) when a window in another space comes to the front, or when LiltSpace switches spaces or hides windows, Alt, Tab and Esc are checked solely to tell whether you picked a window with Alt + Tab; (2) while the getting-started guide is on screen, the shortcut keys shown on its card are checked solely to light up the matching key pictures. Key presses are never recorded or transmitted.
- **Screen / DWM thumbnails:** Used solely in memory to render slide transition frames and live previews inside Spaces Overview. Captures are never written to disk or sent over the network.

### 6. Changes to This Policy
If this policy is updated, the revised version and effective date will be published at this URL in the official repository.

### 7. Contact
For privacy questions or inquiries, please open an issue at:  
https://github.com/sasuke-pk10/LiltSpace/issues

---

## 日本語

### 1. 概要
LiltSpace は、Windows 10 / 11 向けの無料の仮想スペース管理アプリです。ユーザーのプライバシーを尊重し、個人情報を外部収集しないローカル完結型の設計としています。

### 2. 個人情報の収集について
**LiltSpace は、個人情報・テレメトリ・利用統計・クラッシュレポート・キー入力・マウス操作履歴・ウィンドウタイトル・画面内容を外部サーバーへ収集・保存・送信・第三者提供することは一切ありません。**

### 3. ネットワーク通信について（任意・自動更新チェックのみ）
LiltSpace が外部ネットワークへ通信するのは、新しいバージョンの確認と取得のときだけです。方法は入手経路によって異なります。

**Microsoft Store（MSIX）版:** Microsoft Store の公式 API（`Windows.Services.Store.StoreContext`）を通じて、LiltSpace の更新があるかを Windows に問い合わせ、ダウンロードとインストールを Windows に依頼するだけです。通信は Windows と Microsoft Store が Microsoft のプライバシー条件のもとで行い、LiltSpace 自身が他のサーバーへ接続したり、GitHub Releases を使ったり、独自にデータを送ったりすることはありません。ダウンロードとインストールは Microsoft Store が行い、アプリの再起動は「更新して再起動」を押したときだけです。

**MSI 版（GitHub Releases）:**

- **通信先:** 公式リポジトリ（`sasuke-pk10/LiltSpace`）に関する GitHub 公式ホストのみ（`api.github.com` / `github.com` / `objects.githubusercontent.com` / `release-assets.githubusercontent.com` / `github-releases.githubusercontent.com`）
- **送信内容:** 標準的な HTTPS リクエストと、アプリ名・バージョン番号のみの `User-Agent`（例: `LiltSpace/0.1.0`）。端末固有 ID や個人情報は一切送信しません。
- **改ざん検証:** 取得した MSI インストーラは公開されている SHA-256 ハッシュと照合し、一致した場合のみユーザーへ更新を案内します。

**ポータブル版**（MSI インストール先以外から実行した場合）: 更新の確認・取得を一切行わず、ネットワークへ接続しません。

**無効化（オプトアウト・全版共通）:** 設定画面の「自動で更新を確認」をオフにするか、`%LOCALAPPDATA%\LiltSpace\settings.json` で `"auto_update": { "enabled": false }` を設定すると、LiltSpace 自身は自動で確認せず、「更新を確認」を自分で押したときだけ確認します。なお Microsoft Store 版では、LiltSpace の設定とは別に、Microsoft Store の設定（「アプリの更新」）に従って Store がアプリを更新することがあります。

### 4. ローカル保存データについて
LiltSpace が作成する設定・一時ファイルはすべてユーザー端末内の `%LOCALAPPDATA%\LiltSpace\` にのみ保存されます。

- `settings.json` — ショートカットキー、テーマ、動作設定
- `session-layout.json` — 再起動時のスペース構成復元用スナップショット
- `recovery-session*.json` — 異常終了時に非表示ウィンドウを確実に復元するための先書きジャーナル
- `log.txt` — ローカル動作ログ（1 MB で自動ローテーション。自動送信は行いません）
- `app.ico` / `app-<theme>.ico` — テーマ連動アイコン
- `updates/` — SHA-256 検証済みの更新 MSI 一時保存先（MSI 版のみ）

これらのファイルは `%LOCALAPPDATA%\LiltSpace\` フォルダを削除することでいつでも完全に消去できます。

### 5. Windows システム API の利用目的
LiltSpace は、モニター独立仮想スペース・スペース一覧・タスクバークリック追従を実現するため、以下の Windows API をローカル端末のメモリ内でのみ使用します。

- **ウィンドウ管理 API（`WinEventHook` / DWM / User32）:** 仮想スペースごとのウィンドウ表示・退避・復元のためにのみ使用します。
- **低レベルマウスフック（`WH_MOUSE_LL`）:** タスクバー上のクリックを検知して該当スペースへ滑らかに追従するためにのみ使用します。操作履歴の記録や外部送信は一切行いません。
- **タッチパッドの入力（Raw Input）：** 設定画面の「タッチパッドの横スワイプ」をオンにしている間だけ読み取り（初期設定はオフ）、指に合わせて画面を動かすためだけに使います。指の位置を記録したり送信したりすることはありません。
- **キーの状態（`GetAsyncKeyState`）：** 次の 2 つのためだけに使います。(1) 別のスペースのウィンドウが前面に出たときや、スペースの切り替えなどでウィンドウを隠すときに、Alt・Tab・Esc が押されたかを見て、Alt + Tab でウィンドウを選んだのかを見分けます。(2) 使い方の案内を表示している間、カードに出ているショートカットキーが押されているかを見て、絵のキーを光らせます。押したキーを記録したり送信したりすることはありません。
- **画面キャプチャ / DWM サムネイル:** スライド遷移アニメーションおよびスペース一覧のライブプレビュー表示のためメモリ内でのみ使用し、ファイル保存や外部送信は行いません。

### 6. 本ポリシーの変更
本ポリシーを変更する場合は、本ページの更新および最終更新日の改定をもって公表します。

### 7. お問い合わせ
プライバシーに関するお問い合わせは以下よりご連絡ください：  
https://github.com/sasuke-pk10/LiltSpace/issues
