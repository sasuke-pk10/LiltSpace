<div align="center">

<img src="installer/LiltSpace.Msix/Assets/Square44x44Logo.altform-unplated_targetsize-256.png" width="112" alt="LiltSpace のアイコン">

# LiltSpace

**モニターごとに、別々のスペース。**<br>
片方の画面を切り替えても、もう片方はそのまま。Windows 10 / 11 用の無料アプリです。

<p>
<a href="https://apps.microsoft.com/detail/9PHB5M974535">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://get.microsoft.com/images/ja%20light.svg">
    <img src="https://get.microsoft.com/images/ja%20dark.svg" alt="Microsoft Store で入手" height="56">
  </picture>
</a>
</p>

[できること](#できること) ・ [ショートカットキー](#ショートカットキー) ・ [くわしい動作](#くわしい動作) ・ [サポート](#サポート) ・ [English](#english)

<br>

<img src="docs/images/per-monitor-spaces.webp" width="100%" alt="2 台のモニターの画面が別々に切り替わる様子。右の画面のスペースを 2 回切り替えても左はそのままで、カーソルを左へ移すと今度は左の画面だけが切り替わる">

<sub>どちらの画面も実際の録画です。モニターの枠・カーソル・キーの表示は、説明のために重ねています。</sub>

<br>

</div>

Windows の仮想デスクトップは、切り替えるとすべての画面が一緒に変わります。LiltSpace なら、資料は左に開いたまま、右の画面だけを仕事用から休憩用へ切り替えられます。

## できること

### 開いているウィンドウを、ひと目で見渡す

`Ctrl + Alt + ↑` かトレイアイコンのクリックで、スペース一覧が開きます。ウィンドウは実際の位置関係に近い並びで、重ならない最大の大きさで表示されます。上のカードを押すと、そのスペースへ移ります。

<img src="docs/images/overview.webp" width="100%" alt="キー操作でスペース一覧が開き、重なっていたウィンドウが広がって並ぶ。上のスペース 2 のカードを押すと、そのスペースが画面いっぱいに広がる">

### ドラッグで片づける

ウィンドウを上のカードへ運ぶと、そのスペースへ移ります。カードの間で少し止めると、カードがよけて、そこに新しいスペースを作れます。スペースごと別のモニターへ移すこともできます。

<img src="docs/images/drag-to-space.webp" width="100%" alt="買いものメモのウィンドウをスペース 2 のカードへドラッグして移し、続けてチャットのウィンドウをカードの間で止めて新しいスペースを作る">

### 好みの色とキーに変える

テーマは 6 色。ショートカットキーや自動起動も、同じ設定画面で変えられます。変更はすぐに反映されます。

<p align="center">
<img src="docs/images/themes.webp" width="620" alt="設定画面で 6 つのカラーテーマを順に選び、画面の色がその場で変わる">
</p>

### 毎日使うための工夫

- **タスクバーから迷わず戻れる：** 別のスペースにあるアプリをタスクバーでクリックすると、そのスペースへ自動で切り替わります。
- **モニターを抜き差ししても元どおり：** 接続の組み合わせごとに、スペースとウィンドウの位置を覚えています。
- **ウィンドウを見失わない：** 万が一アプリが強制終了しても、隠れていたウィンドウを画面に戻します。
- **データを集めない：** 個人情報や操作履歴を外部へ送りません。通信は更新の確認と取得だけです。

## インストール

<p>
<a href="https://apps.microsoft.com/detail/9PHB5M974535">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://get.microsoft.com/images/ja%20light.svg">
    <img src="https://get.microsoft.com/images/ja%20dark.svg" alt="Microsoft Store で入手" height="48">
  </picture>
</a>
</p>

Microsoft Store で「インストール」を押し、スタートメニューから **LiltSpace** を起動します。初回は、実際のスペースを動かしながら覚える 1 分ほどの案内が出ます（途中でスキップできます）。更新も Store から自動で届きます。

- **対応環境：** Windows 10 / 11（64 ビット、x64）。追加のランタイムは不要です。
- **アンインストール：** Windows の「設定 → アプリ → インストールされているアプリ」から行えます。

## ショートカットキー

| 操作 | ショートカットキー |
| --- | --- |
| 左のスペースへ切替 | `Ctrl + Alt + ←` |
| 右のスペースへ切替 | `Ctrl + Alt + →` |
| アクティブウィンドウを左のスペースへ移動 | `Ctrl + Alt + Shift + ←` |
| アクティブウィンドウを右のスペースへ移動 | `Ctrl + Alt + Shift + →` |
| スペース一覧（Spaces Overview）を開く / 閉じる | `Ctrl + Alt + ↑` |
| 現在のモニターにスペースを追加 | `Ctrl + Alt + N` |
| 現在のスペースを削除（ウィンドウは隣へ合流） | `Ctrl + Alt + W` |

初期設定のキーです。すべて設定画面から変更できます。はじめての案内は、トレイアイコンの右クリックメニューの「**使い方を見る**」で、いつでも見直せます。

## タッチパッドの横スワイプ（試験的）

3 本指か 4 本指を左右へ動かすと、画面が指についてきます。途中で止めれば止まり、戻せば戻り、払えば隣のスペースへ切り替わります。

初期設定はオフです。次の手順で使えるようになります。

1. LiltSpace の設定画面で「**タッチパッドの横スワイプ**」を「3本指」か「4本指」にする
2. 「**Windows の設定を開く**」を押し、開いた画面の「関連設定」にある「**高度なジェスチャ**」を選ぶ
3. 手順 1 と同じ本数の欄（「3本指ジェスチャの構成」か「4本指ジェスチャの構成」）で、「**左方向にスワイプ**」と「**右方向にスワイプ**」を「**何もしない**」にする

手順 2 と 3 を省くと、Windows 標準の動作（アプリやデスクトップの切り替え）も同時に動きます。「高度なジェスチャ」が見つからないときは、「3本指ジェスチャ」か「4本指ジェスチャ」の「スワイプ」を「何もしない」にしてください。この場合は、上下のスワイプも止まります。

画面が動きすぎるときは「**指を動かす量**」を「大きめ」に、あまり動かないときは「少なめ」にします。どのモニターが切り替わるかは「**切り替えの対象モニター**」の設定に従います（初期設定はカーソルのあるモニター）。使うのをやめるときは「オフ」にし、Windows 側の設定も元に戻してください。

> [!NOTE]
> 精密タッチパッドのある PC で使えます。管理者として実行しているアプリが前面にある間はスワイプが届かないため、ショートカットキーを使ってください。開発者の手元に対応する PC がなく、実機での確認がまだのため「試験的」としています。うまく動かないときは、PC の機種名と `%LOCALAPPDATA%\LiltSpace\log.txt` を添えて [Issues](https://github.com/sasuke-pk10/LiltSpace/issues) で知らせてください。

## くわしい動作

<details>
<summary>スペースとモニター</summary>
<br>

サブモニターを切り替えてもメインモニターの作業画面はそのまま。各モニターごとにスペースを追加・削除・ドラッグ並び替え・**別モニターへのスペース丸ごと移動**ができます。外部モニターを抜き差ししても、その接続構成で使っていたスペースとウィンドウの位置・サイズ・最大化を自動で戻します（接続構成はモニターと接続端子の組み合わせで見分けるため、同じモニターでも別の端子やドックにつなぐと別の構成として覚えます）。

</details>

<details>
<summary>ウィンドウの隠し方とタスクバー</summary>
<br>

他スペースのウィンドウを既定で「**タスクバーに残す**（画面外退避＋必要時最小化フォールバック）」で管理し、タスクバーのアプリをクリックすると先行カバー＋滑らかなスライド遷移でそのスペースへ自動追従します。設定から「**タスクバーからも隠す**」へライブ切替も可能です。

</details>

<details>
<summary>切り替えの動きとスペース一覧</summary>
<br>

DWM VSync（`DwmFlush`）に同期した水平スライドアニメーションと、壁紙をなめらかにぼかした背景の上に、開いているウィンドウを枠なしのライブ表示で並べる「スペース一覧」を搭載。ウィンドウのドラッグ＆ドロップ（別スペース・別モニター・ステージ直接ドロップ）やホバー時の隣接スペース移動ボタンに対応します。ウィンドウを上部バーのカードの間や端で少し止めると、カードがよけて、その位置に新しいスペースを作れます。スペースを別モニターへ移すときは、上部バーのどこで離しても一番近いスペースの隣に入ります。ウィンドウは macOS の Mission Control のように、実際の位置関係をなるべく保ったまま、重ならない最大の大きさで段違いに並びます。

</details>

<details>
<summary>設定画面とテーマ</summary>
<br>

トレイ右クリックメニューの「**設定...**」から、6 テーマ（`クラシック・ブルー` / `フォレスト` / `抹茶・和紙` / `すみれ` / `プラム・ボタニカル` / `モノ・スレート`）・自動起動・前回スペース構成の自動復元・対象モニター・ウィンドウの隠し方・タッチパッドの横スワイプ・全 7 ショートカットキーをライブ変更できます。テーマ変更時はタイトルバーとタスクトレイのアイコンも連動して切り替わります（MSI／ポータブル版はタスクバーとスタートメニューのアイコンも連動。Microsoft Store 版のタスクバー・スタートメニューのアイコンは OS の仕様によりパッケージのロゴで固定されます）。

</details>

<details>
<summary>自動更新</summary>
<br>

Microsoft Store の公式の仕組みで更新を確認し、裏で準備します。トレイメニューと設定画面の「**更新して再起動**」を押すと、すべてのウィンドウを戻してから更新し、直前のスペース構成で起動し直します。設定の「自動で更新を確認」をオフにすると、自分で「更新を確認」を押したときだけ確認します。

</details>

<details>
<summary>異常終了への備え</summary>
<br>

先書きジャーナル（`recovery-session*.json`）＋独立監視プロセス（`--watchdog`）＋起動時自動復元＋未捕捉例外緊急復元＋緊急コマンド（`--restore`）により、万が一アプリが強制終了してもウィンドウが取り残されません。

</details>

<details>
<summary>タスクバーへのピン留め</summary>
<br>

設定画面が開いている状態でタスクバーの **LiltSpace アイコンを右クリック →「タスクバーにピン留めする」** でピン留めできます。

- **未起動のときにクリック**：LiltSpace を起動し、設定画面を開きます。
- **すでに起動中のときにクリック**：設定画面を前面に表示します。
- **Windows 自動起動時**：`--background` 付きで起動し、静かにタスクトレイへ常駐します。

</details>

<details>
<summary>設定ファイルと通信</summary>
<br>

設定・ログ・キャッシュはすべてローカル端末内の `%LOCALAPPDATA%\LiltSpace\` にのみ保存されます：

- `settings.json`：ショートカットキー、`theme`、`recent_themes`、`hide_mode`（`minimize` / `hide`）、`target_monitor_mode`（`cursor` / `active_window`）、`restore_layout_on_restart`、`touchpad_swipe_fingers`（`0` / `3` / `4`。`0` はオフ）、`touchpad_swipe_travel`（`short` / `standard` / `long`）、`auto_update`
- `app-<theme>.ico` / `app.ico`：テーマ連動アイコン
- `log.txt`：ローカル動作ログ（1 MB 自動ローテーション）
- `session-layout.json`：モニター構成ごとのスペース・ウィンドウ配置の記憶（最大 16 構成。「終了後もスペース構成を記憶」がオンのときだけ保存し、同じサインイン中にアプリを開き直したときに使います。異常終了・ログオフ・「すべてのウィンドウを戻す」で消去）
- `updates/`：SHA-256 検証済み更新 MSI の一時保存先

LiltSpace は個人情報・テレメトリ・画面内容・操作履歴を一切外部送信しません。外部通信は更新の確認と取得のみで、MSI 版は公式 GitHub Releases、Microsoft Store 版は Microsoft Store（Windows 経由）だけを使います。設定の「自動で更新を確認」をオフ（`settings.json` の `"auto_update": { "enabled": false }`）にすると、自分で確認したとき以外は通信しません。詳細は [PRIVACY.md](PRIVACY.md) をご覧ください。

</details>

## 開発者向け

[![CI](https://github.com/sasuke-pk10/LiltSpace/actions/workflows/ci.yml/badge.svg)](https://github.com/sasuke-pk10/LiltSpace/actions/workflows/ci.yml)

<details>
<summary>コマンドラインオプション</summary>
<br>

| オプション | 内容 |
| --- | --- |
| `LiltSpace.exe` | 常駐起動（設定画面を表示。はじめて起動したときは使い方の案内） |
| `LiltSpace.exe --background` | トレイ常駐のみ（設定画面を開かない） |
| `LiltSpace.exe --settings` | 設定画面を表示して常駐起動（はじめて起動したときは使い方の案内） |
| `LiltSpace.exe --restore` | ジャーナルに残った非表示ウィンドウを緊急復元 |
| `LiltSpace.exe --version` | バージョン表示 |
| `LiltSpace.exe --help` | ヘルプ表示 |

</details>

<details>
<summary>ソースからのビルド</summary>
<br>

要件：.NET 10 SDK（単一 `.exe` は Windows / macOS / Linux いずれからもクロスビルド可能。MSI パッケージングは Windows 環境の WiX v5 SDK を使用）

```bash
# 単体テスト実行
dotnet test tests/Core.Tests/Core.Tests.csproj -c Release

# 単一ファイル自己完結 win-x64 .exe のビルド（出力: dist/LiltSpace.exe）
dotnet publish src/App/App.csproj -c Release -r win-x64 -o dist

# WiX v5 Per-User MSI のビルド（Windows 上で実行）
dotnet build installer/LiltSpace.Installer/LiltSpace.Installer.wixproj -c Release -p:ProductVersion=1.4.0 -p:PublishDir=../../dist

# Microsoft Store / サイドロード向け MSIX パッケージのビルド（Windows 上で実行）
pwsh -File installer/LiltSpace.Msix/Build-Msix.ps1 -PublishDir dist -OutputMsixPath dist/LiltSpace-v1.4.0-win-x64.msix -Version 1.4.0 -TestSign
```

実機チェック項目は [docs/manual-test.md](docs/manual-test.md)、Microsoft Store 提出手順は [docs/microsoft-store-submission.md](docs/microsoft-store-submission.md) を参照してください。

</details>

## サポート

- **バグ報告・要望：** [GitHub Issues](https://github.com/sasuke-pk10/LiltSpace/issues)（困ったときの対処は [SUPPORT.md](SUPPORT.md)）
- **プライバシーポリシー：** [PRIVACY.md](PRIVACY.md)
- **セキュリティ：** [SECURITY.md](SECURITY.md)

## English

**A separate space for every monitor.** LiltSpace is a free, lightweight native app for Windows 10/11. Switch the spaces on one monitor while the others stay exactly as they are.

- **Spaces Overview** (`Ctrl + Alt + ↑`): see every open window live, and drag windows between spaces and monitors.
- **Taskbar follow**: click an app on the taskbar to slide to the space it lives in.
- **Crash recovery**: hidden windows are brought back even if the app is terminated unexpectedly.
- **No data collection**: the only network access is checking for and downloading updates.

[Get it from the Microsoft Store](https://apps.microsoft.com/detail/9PHB5M974535) · [Privacy Policy](PRIVACY.md) · [Support](SUPPORT.md) · [Security](SECURITY.md)

---

<div align="center">© 2026 sasuke-pk10</div>
