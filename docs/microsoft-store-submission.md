# LiltSpace Microsoft Store（MSIX）提出手順書

ソースコードリポジトリを **Private（非公開）のまま**、Microsoft Store の無料署名と Store 配信を使って **LiltSpace** を公開するための手順です。

---

## 1. 無料の個人開発者アカウント作成 ＆ アプリ名予約

1. **必ず以下の専用ポータル** から個人開発者アカウントを登録します（登録費無料・政府発行の身分証とスマートフォンでの本人確認のみ）：
   - https://storedeveloper.microsoft.com
2. Partner Center にサインインし、**「アプリとゲーム」→「新しい製品」→「MSIX または PWA アプリ」** を選び、アプリ名 **`LiltSpace`** を予約します。
3. 作成したアプリの管理画面から **「製品管理」→「製品 ID（Product identity）」** を開き、以下 3 つの値を控えます：
   - **`Package/Identity/Name`**（例：`12345sasuke-pk10.LiltSpace`）
   - **`Package/Identity/Publisher`**（例：`CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX`）
   - **`Package/Properties/PublisherDisplayName`**（例：ご自身の表示名）

---

## 2. GitHub Actions で Store 提出用 `.msix` をビルド

ローカルに Visual Studio を入れなくても、GitHub Actions（`windows-latest`）から 1 クリックで Store 提出用の `.msix` を生成できます。

1. GitHub リポジトリの **Settings → Secrets and variables → Actions → Variables** に以下 3 つを登録します（毎回手入力しなくて済みます）：
   - `STORE_PACKAGE_NAME`：`Package/Identity/Name` の値
   - `STORE_PUBLISHER`：`Package/Identity/Publisher` の値（`CN=...` をそのまま）
   - `STORE_PUBLISHER_DISPLAY_NAME`：`PublisherDisplayName` の値
2. GitHub の **Actions → `Build Microsoft Store MSIX Package` → Run workflow** を実行します。
3. 完了したランの Artifacts から **`LiltSpace-v0.1.1-store-msix`** をダウンロードします。
   - `LiltSpace-v0.1.1-store-x64.msix`：Partner Center へそのままアップロードするパッケージ（マニフェストの `Publisher` と一致する証明書で署名済み。審査通過後に Microsoft が正式なストア証明書で自動再署名します）
   - `LiltSpace-v0.1.1-sideload-test.cer`：手元の Windows 実機でストア提出前にサイドロード動作確認したいときだけ「ローカル コンピューター → 信頼されたユーザー」へ一時インポートして使えるテスト証明書

---

## 3. プライバシーポリシー URL ＆ サポート URL の公開（コードは非公開のまま）

Microsoft Store では、外部から HTTPS で閲覧できる **プライバシーポリシー URL** と **サポート URL** が必須です。  
ソースコードリポジトリは **Private のまま** にして、以下のいずれかで `PRIVACY.md` と `SUPPORT.md` だけを一般公開してください：

- **方法 A（もっとも簡単）**: 公開用の空リポジトリ（例：`sasuke-pk10/liltspace-docs`）を作成し、本リポジトリの `PRIVACY.md` と `SUPPORT.md` だけを置いて GitHub URL（または GitHub Pages）を使う。
- **方法 B**: ご自身の Web サイト / Notion 公開ページ等に `PRIVACY.md` と `SUPPORT.md` の内容を掲載し、その HTTPS URL を指定する。

---

## 4. Partner Center 提出時の入力ガイド

### ストア掲載用のロゴ画像
以下の高解像度 PNG をそのまま利用できます：
- 300×300 アプリロゴ：`installer/LiltSpace.Msix/Assets/Square150x150Logo.scale-200.png`
- 620×300 ワイドロゴ：`installer/LiltSpace.Msix/Assets/Wide310x150Logo.scale-200.png`

### 審査員向けメモ（Notes for certification — そのまま英語でコピペ可能）

`runFullTrust` およびタスクバークリック検知用 `WH_MOUSE_LL` の利用目的を明確に伝えておくと、審査がスムーズに通ります：

```text
LiltSpace is a native Win32 desktop productivity utility that provides per-monitor independent virtual spaces and a Spaces Overview for Windows 10/11.

1. Why runFullTrust is required:
LiltSpace organizes standard Win32 desktop application windows across monitors using Win32 window management APIs (EnumWindows, SetWindowPos, ShowWindow, DwmRegisterThumbnail, SetWinEventHook, RegisterHotKey) and runs a resident system tray icon with native overlays. These desktop window management APIs require full-trust Win32 execution.

2. Use of WH_MOUSE_LL (Low-Level Mouse Hook):
LiltSpace registers a low-level mouse hook strictly to detect mouse clicks over the Windows taskbar area so that clicking a taskbar button belonging to another virtual space smoothly switches to that window's space. Mouse coordinates and click events are never logged, stored, or transmitted.

3. Startup Task:
The declared desktop:StartupTask ("LiltSpaceStartup") defaults to Enabled="false". Users can opt in via the in-app Settings window or Windows Settings > Apps > Startup, which launches LiltSpace silently to the system tray with "--background".

4. Updates:
When running as an MSIX / Microsoft Store package, LiltSpace never downloads or installs code from outside the Store; its GitHub updater is not used. Updates come exclusively from the Microsoft Store through the official Windows.Services.Store.StoreContext API: the app checks for a Store package update, lets Windows download it in the background when allowed, and installs it only after the user presses "更新して再起動" (Update and restart) in the tray menu or Settings window. Before installing, LiltSpace restores every hidden window and registers itself for restart. The app makes no other network calls and collects no telemetry or personal data. Automatic checks can be turned off in Settings ("自動で更新を確認").

5. How to test quickly:
- Launch LiltSpace from the Start Menu (the Settings window and system tray icon appear).
- Press Ctrl+Alt+N to add a virtual space on the active monitor.
- Press Ctrl+Alt+Left / Ctrl+Alt+Right to switch spaces independently per monitor.
- Press Ctrl+Alt+Up (or left-click the tray icon) to open Spaces Overview.
- Right-click the tray icon and choose "終了" (Quit) to restore all windows and exit cleanly.
```

---

## 5. ローカル Windows 実機での MSIX サイドロード事前検証

Partner Center へ提出する前に手元の Windows PC で実機確認する手順です：

1. Windows の **「設定 → システム → 開発者向け」** で開発者モード（またはサイドロード）を有効にします。
2. ダウンロードした `LiltSpace-v0.1.1-sideload-test.cer` を右クリック →「証明書のインストール」→「**ローカル コンピューター**」→「証明書をすべて次のストアに配置する」→「**信頼されたユーザー（Trusted People）**」へインストールします。
3. `LiltSpace-v0.1.1-store-x64.msix` をダブルクリックしてインストールし、[docs/manual-test.md](manual-test.md) の項目（スペース切替・Overview・設定画面の自動起動トグルが Windows 設定 → スタートアップと連動すること・トレイメニューと設定画面の「更新を確認」を押すと、サイドロード版のため「Microsoft Store から入手した版ではない」旨の案内が出て異常終了しないこと）を確認します。
4. 確認後、Windows の「設定 → アプリ → インストールされているアプリ」からアンインストールできます。
