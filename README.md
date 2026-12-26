# QImgViewer

Windows11向けのシンプルな画像ビューワーです。
エクスプローラーの並び順のまま画像をめくれます。

## ダウンロード

**[QImgViewer v1.0.0 をダウンロード（Windows x64）](https://github.com/ALLAN-mfQ/QImgViewer/releases/download/v1.0.0/QImgViewer-1.0-win-x64.zip)**


## 主な機能

- 開いているエクスプローラーの並び順で画像を表示
- ホイールでズーム、中央ボタンドラッグでパン
- 回転、左右反転、全画面表示、背景色の変更
- アニメーションGIFの再生
- スライドショー（切り替え効果、ランダム再生等を設定可能）
- キーボードとマウスの割り当て変更
- 複数ウィンドウの同時起動
- 設定はアプリのフォルダに保存（レジストリは不使用）

## 対応形式

JPG / PNG / BMP / GIF / TIFF / ICO / WebP / HEIC / AVIF

WebP、HEIC、AVIFは、Windowsのコーデック拡張が必要な場合があります。

## 動作環境

- Windows 11 (x64)
- .NET のインストールは不要（ランタイム同梱）
<img width="1280" height="720" alt="collage" src="https://github.com/user-attachments/assets/909d1353-29c9-4898-8238-c354fff316b7" />
<img width="720" height="899" alt="collage2" src="https://github.com/user-attachments/assets/1392d11f-fe1c-4ef3-aae3-2790fb1ed642" />

## 使い方

1. ZIPを、書き込みできるフォルダに展開します（中のファイルは同じ場所に置いてください）。
2. `QImgViewer.exe` を起動し、画像をドラッグ＆ドロップします。
3. 右クリックでメニューを表示します。

## 主な操作（初期設定）

| 操作 | 機能 |
|---|---|
| `←` / `→` | 前の画像 / 次の画像 |
| `Home` / `End` | 最初 / 最後の画像 |
| ホイール | ズーム（`Ctrl` 併用で画像送り） |
| 中央ボタンドラッグ | パン |
| `+` / `-` | 拡大 / 縮小 |
| `0` / `1` | ウィンドウに合わせる / 等倍 |
| `R` / `Shift+R` | 右回転 / 左回転 |
| `H` | 左右反転 |
| `S` / `Shift+S` | スライドショー / ランダム順 |
| `T` | スライドショー効果のオン / オフ |
| `F11` / ダブルクリック | 全画面 |
| `I` | 情報バー |
| `F5` | 一覧と並び順の再読込 |
| `Ctrl+O` / `Ctrl+N` | 開く / 新しいウィンドウ |
| `Ctrl+C` / `Ctrl+Shift+C` | 画像 / パスをコピー |
| `E` / `Delete` | エクスプローラーで表示 / ごみ箱へ移動 |
| `Ctrl+K` | ショートカット設定 |
| `Esc` | 停止 / 全画面解除 / 閉じる |

## 制限事項

- エクスプローラーでフォルダを開いていない場合や、デスクトップ上の画像は名前順になります。
- グループ化したフォルダは、順番が一致しないことがあります。
- アニメーションWebPは静止画として表示します。

## ビルド方法

Visual Studio 2026（「.NET デスクトップ開発」ワークロード）で `QImgViewer.csproj` を開いてビルドします。

配布用のビルド:

```
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true
```

## 作者

キュー
