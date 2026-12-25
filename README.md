# LiltSpace

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform: Windows 10 / 11 (x64)](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D6.svg)](#システム要件)
[![CI](https://github.com/sasuke-pk10/LiltSpace/actions/workflows/ci.yml/badge.svg)](https://github.com/sasuke-pk10/LiltSpace/actions/workflows/ci.yml)

**モニターごとに独立した仮想スペース**を Windows 10 / 11 へもたらす、無料・オープンソースのネイティブ Win32 常駐アプリです。  
Per-User MSI インストーラ（管理者権限・UAC 不要）または単一 `.exe` として配布しており、追加ランタイムの事前インストールなしですぐに使い始められます。

> **English Summary:** *LiltSpace* is a free, open-source, lightweight native Win32 utility for Windows 10/11 that gives every monitor its own independent virtual spaces, complete with VSync-synchronized slide transitions, a frosted Spaces Overview with live DWM thumbnails, taskbar click-to-follow, and 5-layer crash recovery.  
> [Releases](https://github.com/sasuke-pk10/LiltSpace/releases) · [Privacy Policy](PRIVACY.md) · [Support](SUPPORT.md) · [Security](SECURITY.md) · [License (MIT)](LICENSE)

![2台のモニターで、左はスペース1のまま、右だけスペース2に切り替えた様子](docs/images/per-monitor-spaces.png)

![スペース一覧。上部にスペースのカード、下に開いているウィンドウが実際の位置関係に近い並びで表示されている](docs/images/overview.png)

---

## 主な機能

- **モニター独立の仮想スペース（無制限＋ページング）**  
  サブモニターを切り替えてもメインモニターの作業画面はそのまま。各モニターごとにスペースを追加・削除・ドラッグ並び替え・**別モニターへのスペース丸ごと移動**ができます。外部モニターを抜き差ししても、その接続構成で使っていたスペースとウィンドウの位置・サイズ・最大化を自動で戻します（接続構成はモニターと接続端子の組み合わせで見分けるため、同じモニターでも別の端子やドックにつなぐと別の構成として覚えます）。
- **タスクバーに残す隠し方（画面外退避 Parking）＆ クリック追従切替**  
  他スペースのウィンドウを既定で「**タスクバーに残す**（画面外退避＋必要時最小化フォールバック）」で管理し、タスクバーのアプリをクリックすると先行カバー＋滑らかなスライド遷移でそのスペースへ自動追従します。設定から「**タスクバーからも隠す**」へライブ切替も可能です。
- **VSync 同期スライド遷移 ＆ スペース一覧（Spaces Overview）**  
  DWM VSync（`DwmFlush`）に同期した水平スライドアニメーションと、壁紙をなめらかにぼかした背景の上に、開いているウィンドウを枠なしのライブ表示で並べる「スペース一覧」を搭載。ウィンドウのドラッグ＆ドロップ（別スペース・別モニター・ステージ直接ドロップ）やホバー時の隣接スペース移動ボタンに対応します。ウィンドウを上部バーのカードの間や端で少し止めると、カードがよけて、その位置に新しいスペースを作れます。スペースを別モニターへ移すときは、上部バーのどこで離しても一番近いスペースの隣に入ります。ウィンドウは macOS の Mission Control のように、実際の位置関係をなるべく保ったまま、重ならない最大の大きさで段違いに並びます。
- **Windows 11 ダーク Fluent 設定画面 ＆ 精選 6 テーマ＋連動アイコン**  
  トレイ右クリックメニューの「**設定...**」から、6 テーマ（`クラシック・ブルー` / `フォレスト` / `抹茶・和紙` / `すみれ` / `プラム・ボタニカル` / `モノ・スレート`）・自動起動・前回スペース構成の自動復元・対象モニター・ウィンドウの隠し方・全 7 ショートカットキーをライブ変更できます。テーマ変更時はタイトルバーとタスクトレイのアイコンも連動して切り替わります（MSI／ポータブル版はタスクバーとスタートメニューのアイコンも連動。Microsoft Store 版のタスクバー・スタートメニューのアイコンは OS の仕様によりパッケージのロゴで固定されます）。
- **Per-User MSI インストーラ ＆ 自動更新（Microsoft Store 版・MSI 版）**  
  WiX v5 による Per-User MSI（`%LOCALAPPDATA%\Programs\LiltSpace\LiltSpace.exe`）で管理者権限なしにインストール・アンインストール可能。MSI 版は GitHub Releases の新バージョンを SHA-256 検証付きで、Microsoft Store 版は Microsoft Store の公式の仕組みで更新を確認し、裏で準備します。トレイメニューと設定画面の「**更新して再起動**」を押すと、すべてのウィンドウを戻してから更新し、直前のスペース構成で起動し直します。設定の「自動で更新を確認」をオフにすると、自分で「更新を確認」を押したときだけ確認します（ポータブル版は自動更新を行いません）。
- **5 層クラッシュ安全設計**  
  先書きジャーナル（`recovery-session*.json`）＋独立監視プロセス（`--watchdog`）＋起動時自動復元＋未捕捉例外緊急復元＋緊急コマンド（`--restore`）により、万が一アプリが強制終了してもウィンドウが取り残されません。

---

## システム要件

- **OS:** Windows 10 (64-bit) / Windows 11 (64-bit)
- **アーキテクチャ:** x64
- **追加ランタイム:** 不要（.NET 10 自己完結ネイティブ単一実行ファイル）

---

## インストール方法

### 方法 A：MSI インストーラで導入する（おすすめ）

1. [GitHub Releases](https://github.com/sasuke-pk10/LiltSpace/releases) から `LiltSpace-v1.2.0-win-x64.msi` をダウンロードします。
2. `.msi` をダブルクリックしてインストールします（管理者権限・UAC 不要）。

以下が自動でセットアップされ、インストール完了後に設定画面が開きます：
- インストール先：`%LOCALAPPDATA%\Programs\LiltSpace\LiltSpace.exe`
- スタートメニューショートカット：`LiltSpace`
- Windows の **「設定 → アプリ → インストールされているアプリ」** への登録（アンインストール時に自動起動設定も自動削除）

### 方法 B：ポータブル `.exe` として試用する

[GitHub Releases](https://github.com/sasuke-pk10/LiltSpace/releases) に同梱している単一ファイル `LiltSpace.exe` を任意のフォルダに置いてそのまま起動できます（ポータブル実行時はバックグラウンドでの自動更新ダウンロードは行いません）。

> **初回起動時の SmartScreen について**  
> MSI 版・ポータブル版は未署名のため、初回起動時に Windows Defender SmartScreen の確認画面が表示されることがあります。公式 GitHub Release に添付されている `.sha256` ファイルでハッシュ一致を確認のうえ実行してください。現在、オープンソース向けコード署名・Microsoft Store 公開の準備を進めています。

### タスクバーへのピン留め

設定画面が開いている状態でタスクバーの **LiltSpace アイコンを右クリック →「タスクバーにピン留めする」** でピン留めできます。

- **未起動のときにクリック**：LiltSpace を起動し、設定画面を開きます。
- **すでに起動中のときにクリック**：設定画面を前面に表示します。
- **Windows 自動起動時**：`--background` 付きで起動し、静かにタスクトレイへ常駐します。

---

## ショートカットキー（既定）

| 操作 | ショートカットキー |
| --- | --- |
| 左のスペースへ切替 | `Ctrl + Alt + ←` |
| 右のスペースへ切替 | `Ctrl + Alt + →` |
| アクティブウィンドウを左のスペースへ移動 | `Ctrl + Alt + Shift + ←` |
| アクティブウィンドウを右のスペースへ移動 | `Ctrl + Alt + Shift + →` |
| スペース一覧（Spaces Overview）を開く / 閉じる | `Ctrl + Alt + ↑` |
| 現在のモニターにスペースを追加 | `Ctrl + Alt + N` |
| 現在のスペースを削除（ウィンドウは隣へ合流） | `Ctrl + Alt + W` |

> **ヒント**：タスクトレイのアイコンを **左クリック** しても「スペース一覧」を開閉できます。すべてのショートカットは設定画面から自由に変更できます。

---

## 設定ファイルとプライバシー

設定・ログ・キャッシュはすべてローカル端末内の `%LOCALAPPDATA%\LiltSpace\` にのみ保存されます：

- `settings.json`：ショートカットキー、`theme`、`recent_themes`、`hide_mode`（`minimize` / `hide`）、`target_monitor_mode`（`cursor` / `active_window`）、`restore_layout_on_restart`、`auto_update`
- `app-<theme>.ico` / `app.ico`：テーマ連動アイコン
- `log.txt`：ローカル動作ログ（1 MB 自動ローテーション）
- `session-layout.json`：モニター構成ごとのスペース・ウィンドウ配置の記憶（最大 16 構成。「終了後もスペース構成を記憶」がオンのときだけ保存し、同じサインイン中にアプリを開き直したときに使います。異常終了・ログオフ・「すべてのウィンドウを戻す」で消去）
- `updates/`：SHA-256 検証済み更新 MSI の一時保存先

**プライバシー:** LiltSpace は個人情報・テレメトリ・画面内容・操作履歴を一切外部送信しません。外部通信は更新の確認と取得のみで、MSI 版は公式 GitHub Releases、Microsoft Store 版は Microsoft Store（Windows 経由）だけを使います。設定の「自動で更新を確認」をオフ（`settings.json` の `"auto_update": { "enabled": false }`）にすると、自分で確認したとき以外は通信しません。詳細は [PRIVACY.md](PRIVACY.md) をご覧ください。

---

## CLI オプション

| オプション | 内容 |
| --- | --- |
| `LiltSpace.exe` | 常駐起動（設定画面を表示） |
| `LiltSpace.exe --background` | トレイ常駐のみ（設定画面を開かない） |
| `LiltSpace.exe --settings` | 設定画面を表示して常駐起動 |
| `LiltSpace.exe --restore` | ジャーナルに残った非表示ウィンドウを緊急復元 |
| `LiltSpace.exe --version` | バージョン表示 |
| `LiltSpace.exe --help` | ヘルプ表示 |

---

## ソースからのビルド方法

要件：.NET 10 SDK（単一 `.exe` は Windows / macOS / Linux いずれからもクロスビルド可能。MSI パッケージングは Windows 環境の WiX v5 SDK を使用）

```bash
# 単体テスト実行
dotnet test tests/Core.Tests/Core.Tests.csproj -c Release

# 単一ファイル自己完結 win-x64 .exe のビルド（出力: dist/LiltSpace.exe）
dotnet publish src/App/App.csproj -c Release -r win-x64 -o dist

# WiX v5 Per-User MSI のビルド（Windows 上で実行）
dotnet build installer/LiltSpace.Installer/LiltSpace.Installer.wixproj -c Release -p:ProductVersion=1.2.0 -p:PublishDir=../../dist

# Microsoft Store / サイドロード向け MSIX パッケージのビルド（Windows 上で実行）
pwsh -File installer/LiltSpace.Msix/Build-Msix.ps1 -PublishDir dist -OutputMsixPath dist/LiltSpace-v1.2.0-win-x64.msix -Version 1.2.0 -TestSign
```

実機チェック項目は [docs/manual-test.md](docs/manual-test.md)、Microsoft Store 提出手順は [docs/microsoft-store-submission.md](docs/microsoft-store-submission.md) を参照してください。

---

## サポート・セキュリティ・ライセンス

- **バグ報告・要望・トラブル対処:** [SUPPORT.md](SUPPORT.md) / [GitHub Issues](https://github.com/sasuke-pk10/LiltSpace/issues)
- **プライバシーポリシー:** [PRIVACY.md](PRIVACY.md)
- **セキュリティ・コード署名ポリシー:** [SECURITY.md](SECURITY.md)
- **ライセンス:** [MIT License](LICENSE) © 2026 sasuke-pk10
