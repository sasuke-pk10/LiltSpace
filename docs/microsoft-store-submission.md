# LiltSpace Microsoft Store（MSIX）提出手順書

Microsoft Store の無料署名と Store 配信を使って **LiltSpace** を公開するための手順です。初回の提出は 1〜5、2 回目以降（バージョンアップ）の提出は 6 を参照してください。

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
3. 完了したランの Artifacts から **`LiltSpace-v1.4.0-store-msix`** をダウンロードします。
   - `LiltSpace-v1.4.0-store-x64.msix`：Partner Center へそのままアップロードするパッケージ（マニフェストの `Publisher` と一致する証明書で署名済み。審査通過後に Microsoft が正式なストア証明書で自動再署名します）
   - `LiltSpace-v1.4.0-sideload-test.cer`：手元の Windows 実機でストア提出前にサイドロード動作確認したいときだけ「ローカル コンピューター → 信頼されたユーザー」へ一時インポートして使えるテスト証明書

---

## 3. プライバシーポリシー URL ＆ サポート URL の公開

Microsoft Store では、外部から HTTPS で閲覧できる **プライバシーポリシー URL** と **サポート URL** が必須です。  
本リポジトリは公開されているため、次の URL をそのまま指定できます（`main` にマージすると自動で最新になります）：

- プライバシーポリシー：`https://github.com/sasuke-pk10/LiltSpace/blob/main/PRIVACY.md`
- サポート：`https://github.com/sasuke-pk10/LiltSpace/blob/main/SUPPORT.md`

別の場所（公開用リポジトリ・自分の Web サイト・Notion 公開ページなど）に内容を写して掲載している場合は、`PRIVACY.md` を変更した版を出すたびに、掲載先の内容も同じに更新してください。

---

## 4. Partner Center 提出時の入力ガイド

### ストア掲載用のロゴ画像
以下の高解像度 PNG をそのまま利用できます：
- 300×300 アプリロゴ：`installer/LiltSpace.Msix/Assets/Square150x150Logo.scale-200.png`
- 620×300 ワイドロゴ：`installer/LiltSpace.Msix/Assets/Wide310x150Logo.scale-200.png`

### ストア掲載用のスクリーンショット
デスクトップ用は PNG で最大 10 枚まで登録でき、4 枚以上が推奨されています。スクリーンショットに GIF などの動く画像は使えません（動画は「トレーラー」として別に登録します）。見た目が変わる版では撮り直し、古い画像を **ストア登録情報 → スクリーンショット** から削除して差し替えます。画像は `dist/store-submit/screenshots-v<バージョン>/` に置きます（`dist/` は Git の管理外）。

v1.3.0 で用意した画像と説明文です（1 枚につき 200 文字まで）。v1.4.0 で増えた「はじめての案内」はこれらの画像に写らないので、撮り直しは要りません：

| ファイル | 説明文（日本語） | 説明文（英語） |
| --- | --- | --- |
| `01-per-monitor-spaces.png` | モニターごとに独立したスペース。片方を切り替えても、もう片方の画面はそのままです。 | Every monitor has its own spaces. Switch one and the other stays exactly as it is. |
| `02-overview.png` | スペース一覧。開いているウィンドウを、実際の位置関係に近い並びでひと目で見渡せます。 | Spaces Overview shows your open windows at a glance, arranged close to where they really are. |
| `03-drag-window.png` | ウィンドウを上のスペースへドラッグするだけで、別のスペースへ移せます。 | Drag a window onto a space at the top to move it there. |
| `04-switch.png` | Ctrl + Alt + ← / → で、隣のスペースへなめらかに切り替わります。 | Press Ctrl + Alt + Left / Right to slide smoothly to the next space. |
| `05-settings.png` | テーマ・ショートカットキー・自動起動などを、1つの画面で変更できます。 | Change the theme, shortcuts, startup and more in a single window. |

`01-per-monitor-spaces.png` は、2 つのスペースの画面をモニターの枠に並べた説明図です。README では `docs/images/` の動く画像（アニメーション WebP）を使っています。`themes.webp` は v1.3.0、ほかは v1.2.0 の画面を録画したもので、`per-monitor-spaces.webp` は 2 台分の録画をモニターの枠に並べています。見た目や動きが変わったら、こちらも撮り直します。

### 審査員向けメモ（Notes for certification — そのまま英語でコピペ可能）

`runFullTrust`、タスクバークリック検知用 `WH_MOUSE_LL`、タッチパッドの読み取りの利用目的を明確に伝えておくと、審査がスムーズに通ります：

```text
LiltSpace is a native Win32 desktop productivity utility that provides per-monitor independent virtual spaces and a Spaces Overview for Windows 10/11.

1. Why runFullTrust is required:
LiltSpace organizes standard Win32 desktop application windows across monitors using Win32 window management APIs (EnumWindows, SetWindowPos, ShowWindow, DwmRegisterThumbnail, SetWinEventHook, RegisterHotKey) and runs a resident system tray icon with native overlays. These desktop window management APIs require full-trust Win32 execution.

2. Use of WH_MOUSE_LL (Low-Level Mouse Hook):
LiltSpace registers a low-level mouse hook strictly to detect mouse clicks over the Windows taskbar area so that clicking a taskbar button belonging to another virtual space smoothly switches to that window's space. Mouse coordinates and click events are never logged, stored, or transmitted.

3. Touchpad input (Raw Input):
The "Touchpad swipe" option ("タッチパッドの横スワイプ") is off by default. Only while the user turns it on, LiltSpace reads precision touchpad contact positions through Raw Input (RIDEV_INPUTSINK), including while other apps are in the foreground, solely to move the screen with the user's fingers. Finger positions are never logged, stored, or transmitted.

4. Startup Task:
The declared desktop:StartupTask ("LiltSpaceStartup") defaults to Enabled="false". Users can opt in via the in-app Settings window or Windows Settings > Apps > Startup, which launches LiltSpace silently to the system tray with "--background".

5. Updates:
When running as an MSIX / Microsoft Store package, LiltSpace never downloads or installs code from outside the Store; its GitHub updater is not used. Updates come exclusively from the Microsoft Store through the official Windows.Services.Store.StoreContext API: the app checks for a Store package update, lets Windows download it in the background when allowed, and installs it only after the user presses "更新して再起動" (Update and restart) in the tray menu or Settings window. Before installing, LiltSpace restores every hidden window and registers itself for restart. The app makes no other network calls and collects no telemetry or personal data. Automatic checks can be turned off in Settings ("自動で更新を確認").

6. How to test quickly:
- Launch LiltSpace from the Start Menu. On the very first launch a short interactive guide appears (press "スキップ" to skip it and open the Settings window); on later launches the Settings window opens. The guide can be reopened from the tray menu ("使い方を見る").
- Press Ctrl+Alt+N to add a virtual space on the active monitor.
- Press Ctrl+Alt+Left / Ctrl+Alt+Right to switch spaces independently per monitor.
- Press Ctrl+Alt+Up (or left-click the tray icon) to open Spaces Overview.
- Right-click the tray icon and choose "終了" (Quit) to restore all windows and exit cleanly.
```

---

## 5. ローカル Windows 実機での MSIX サイドロード事前検証

Partner Center へ提出する前に手元の Windows PC で実機確認する手順です：

1. Windows の **「設定 → システム → 開発者向け」** で開発者モード（またはサイドロード）を有効にします。
2. ダウンロードした `LiltSpace-v1.4.0-sideload-test.cer` を右クリック →「証明書のインストール」→「**ローカル コンピューター**」→「証明書をすべて次のストアに配置する」→「**信頼されたユーザー（Trusted People）**」へインストールします。
3. `LiltSpace-v1.4.0-store-x64.msix` をダブルクリックしてインストールし、[docs/manual-test.md](manual-test.md) の項目（スペース切替・Overview・設定画面の自動起動トグルが Windows 設定 → スタートアップと連動すること・トレイメニューと設定画面の「更新を確認」を押すと、サイドロード版のため「Microsoft Store から入手した版ではない」旨の案内が出て異常終了しないこと）を確認します。
4. 確認後、Windows の「設定 → アプリ → インストールされているアプリ」からアンインストールできます。

---

## 6. バージョンアップ版の提出（2 回目以降）

1. `Directory.Build.props` の `<Version>` を上げた変更を `main` にマージします。Store は前回より大きいバージョンしか受け付けません（例：`1.3.0` → `1.4.0`。パッケージのバージョンは自動で `1.4.0.0` になります）。
2. 手順 2 のワークフローを実行し、Artifacts から `LiltSpace-v1.4.0-store-x64.msix` を取得します。コマンドで取得するなら `gh run download <ランID> -n LiltSpace-v1.4.0-store-msix -D dist/store-submit` です（`dist/` は Git の管理外）。
3. Partner Center でアプリの概要ページを開き、**「更新」（Update）** を押して新しい申請を作成します。前回の申請の内容が引き継がれます。
4. **パッケージ**：新しい `.msix` をアップロードします。前回の `.msix` が一覧に残っていても新しいバージョンが優先して配られますが、不要なら削除してかまいません。
5. **ストア登録情報 → このバージョンの新機能（What's new in this version）**：変更点を記入します（下の例）。
6. **ストア登録情報 → スクリーンショット**：見た目が変わった版では、手順 4 の「ストア掲載用のスクリーンショット」のとおり差し替えます。
7. **審査員向けメモ**：手順 4 の「審査員向けメモ」を最新の文面に貼り替えます（v1.4.0 で「6. How to test quickly」の 1 行目が、はじめての案内の説明に変わりました）。
8. **プライバシーポリシー**：`PRIVACY.md` を変更した版では、手順 3 の掲載先が最新になっていることを確認します（v1.4.0 では、キーの状態を見ることの説明を加えています）。
9. 申請を提出します。審査に通ると、インストール済みのユーザーには Microsoft Store の更新として届きます。

### v1.4.0 の「このバージョンの新機能」の例

```text
・はじめて起動したときに、使い方の案内が出るようになりました。実際のスペースを動かしながら、基本の操作とショートカットキーを 1 分ほどで覚えられます。途中でスキップもできます。
・すでにお使いの方は、画面右下（または「^」の中）のアイコンを右クリックして「使い方を見る」を選ぶと、いつでも見られます。
```

```text
- New: a short interactive guide on first launch. Learn the basics and the keyboard shortcuts in about a minute by moving your own spaces, or skip it at any time.
- Already using LiltSpace? Right-click the tray icon (it may be tucked under "^") and choose "使い方を見る" (Show guide) to see it.
```

### v1.3.0 の「このバージョンの新機能」の例

```text
・タッチパッドの 3 本指か 4 本指の横スワイプで、画面を指に合わせて動かしながらスペースを切り替えられるようになりました（試験的な機能です）。途中で止めたり、戻したりもできます。
・初期設定はオフです。設定画面の「タッチパッドの横スワイプ」で本数を選び、Windows の同じ本数の左右スワイプを「何もしない」にすると使えます。精密タッチパッドが必要です。
```

```text
- New (experimental): swipe left or right with three or four fingers on a touchpad, and the screen follows your fingers as you switch spaces. Pause halfway or swipe back whenever you like.
- It is off by default. Choose the number of fingers under "Touchpad swipe" (タッチパッドの横スワイプ) in Settings, then set the same left and right swipes to "Nothing" in Windows Settings. Requires a precision touchpad.
```

### v1.2.0 の「このバージョンの新機能」の例

```text
・スペース一覧の見た目を一新しました。ウィンドウを枠なしで大きく見せ、影と背景のぼかしをなめらかにし、文字を読みやすくしました。
・スペースを切り替えたときの表示を、ロゴと同じ縦の棒に変えました。今いるスペースの棒だけが高く、色つきになります。
・一覧の開閉中に、背景の壁紙が上下にずれて見えることがある問題を直しました。
```

```text
- Spaces Overview has a new look: larger windows without frames, smoother shadows and background blur, and easier-to-read text.
- Switching spaces now shows the bars from the LiltSpace logo. The space you are in stands taller and in color.
- Fixed the wallpaper sometimes appearing to shift up or down while the overview opens or closes.
```

### v1.1.0 の「このバージョンの新機能」の例

```text
・スペース一覧で、ウィンドウを上部バーのカードの間や端へドラッグして少し止めると、そこに新しいスペースを作れるようになりました。カードがよけて場所が空き、左右に動かすと作る位置もついてきます。
```

```text
- In Spaces Overview, drag a window between the spaces on the top bar (or to either end) and pause for a moment to create a new space right there. The spaces make room, and the spot follows as you move left or right.
```

### v1.0.1 の「このバージョンの新機能」の例

前回 Store で公開した版が v0.3.0 より前なら、その間の変更も書き足します。

```text
・スペース一覧のウィンドウの並び方を一新しました。実際の位置関係をなるべく保ったまま、画面いっぱいに、重ならない最大の大きさで並びます。
・最大化したウィンドウが何枚もあるときも、互い違いに並んで見分けやすくなりました。
・スペースを別のモニターへ移すとき、上部バーのどこで離しても、一番近いスペースの隣に置けるようになりました。
```

```text
- Spaces Overview has a new window layout: windows stay close to their on-screen arrangement and use the whole screen at the largest size that fits without overlapping.
- Several maximized windows are now staggered, so they are easier to tell apart.
- When you move a space to another monitor, you can now drop it anywhere on the top bar, and it lands next to the nearest space.
```

### v0.1.3 の「このバージョンの新機能」の例

```text
・スペース一覧を開いたままスペースを切り替えると、上部のバーはそのままに、下の画面がスペースの境目の黒い帯ごと横へスライドするようになりました。
・スペース一覧で別のスペースのカードをクリックすると、カードからそのスペースの画面が広がって切り替わるようになりました。
・スペース一覧の中で切り替えてから閉じたとき、切替先の画面へなめらかに溶け込むようにしました。
・別のスペースにあるアプリがファイル選択などのダイアログを出したとき、そのスペースへ切り替わらなかったり、ダイアログが隠れたりする問題を直しました。
```

```text
- With Spaces Overview open, switching spaces now slides everything below the spaces bar sideways, with a black divider between spaces.
- Clicking another space's card in Spaces Overview now expands that space from the card to fill the screen.
- Closing Spaces Overview after switching inside it now fades smoothly into the space you switched to.
- Fixed: when an app in another space opened a dialog such as a file picker, LiltSpace sometimes did not switch to that space, or the dialog was hidden.
```

### v0.1.2 の「このバージョンの新機能」の例

```text
・トレイメニューと設定画面から更新を確認できるようになりました。新しいバージョンの準備ができると「更新して再起動」で適用できます。
・設定に「自動で更新を確認」を追加しました（オフにすると、自分で確認したときだけ確認します）。
・ウィンドウをスペースへドロップしたときの吸い込みアニメーションを、画面の描画に合わせてなめらかにしました。
```

```text
- Check for updates from the tray menu or Settings. When an update is ready, "Update and restart" applies it.
- New "Check for updates automatically" setting (turn it off to check only when you ask).
- The fly-in animation when you drop a window onto a space now follows the display refresh for smoother motion.
```
