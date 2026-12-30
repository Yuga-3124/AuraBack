# AuraBack

**Your Desktop, Synced to the Beat.**

Windowsのデスクトップ背面に、再生中の曲・天気・オーディオ・時計を表示するライブ壁紙アプリです。タスクトレイに常駐します。

[![AuraBack PV](https://img.youtube.com/vi/dMxaVaI-0w4/maxresdefault.jpg)](https://youtu.be/dMxaVaI-0w4)

## できること

- **ジャケット壁紙（SMTC）** — 再生中の曲のジャケット・曲名・アーティスト・アルバムをデスクトップ背面に表示。曲の切り替えは画面全体のクロスフェードでつながります。
- **天気** — 現在地（設定で変更可）の天気をアニメーションで表示。データは [Open-Meteo](https://open-meteo.com/) から取得します（APIキー不要）。
- **オーディオ** — 再生中の音に反応するスペクトラム表示。下部に曲情報パネルも出せます。
- **時計** — 時計とバッテリー残量の表示。
- **マルチモニター** — モニターごとに役割（ジャケット／天気／オーディオ／時計／オフ）を割り当て可能。既定ではメインモニターがジャケット、それ以外は左から 天気 → オーディオ → 時計 になります。
- **省電力** — ウィンドウに隠れているときやバッテリー駆動時は描画を落として、前面のアプリとCPUを取り合いません。
- 終了時は壁紙ウィンドウを即座に隠すだけで、元の壁紙は変更しません。

## ダウンロード

[Releases](https://github.com/Yuga-3124/AuraBack/releases) から `AuraBack.zip` をダウンロードして展開し、中の `AuraBack.exe` を実行してください。

- 対応OS: Windows 10 / 11（x64）
- .NET 10 ランタイム同梱の単一ファイルビルドなので、別途インストールは不要です
- 起動するとタスクトレイに常駐します。設定はトレイアイコンのメニューから開けます

## ビルド

必要なもの: Windows、.NET 10 SDK

```bash
dotnet build -c Release
```

配布用（ランタイム同梱・単一ファイル）:

```bash
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

## 技術情報

| 項目 | 内容 |
| --- | --- |
| フレームワーク | .NET 10（ランタイム 10.0.10 同梱） |
| UI | Windows Forms |
| 対象 | net10.0-windows10.0.19041.0 / win-x64 |
| 音声キャプチャ | NAudio.Wasapi 3.3.0 |
| 曲情報 | Windows SMTC（System Media Transport Controls） |
| 天気データ | Open-Meteo API |

公式サイト: https://auraback.debu-dev.loc.cc/

## ライセンス

AuraBack 本体は [MIT License](LICENSE) です。

配布EXEはランタイム同梱の単一ファイルビルドのため、以下の第三者コンポーネントを含みます。

- Microsoft.NETCore.App 10.0.10 / Microsoft.WindowsDesktop.App 10.0.10（win-x64）
- Microsoft.Windows.SDK.NET.Ref 10.0.19041.57（Windows Runtime プロジェクション）
- NAudio.Wasapi 3.3.0 / NAudio.Core 3.3.0（MIT、Copyright 2008-2026 Mark Heath）
- System.Numerics.Tensors 9.0.0（MIT）

.NET の大半のファイルは MIT ライセンスです。Windows 向け配布では、一部バイナリ（単一ファイルに含まれるランタイム、`coreclr.dll`、`Microsoft.DiaSymReader.Native.amd64.dll`）が [.NET Library License](https://dotnet.microsoft.com/dotnet_library_license.htm)、Windows SDK プロジェクションが [Windows SDK License](https://learn.microsoft.com/legal/windows-sdk/license) の対象になります。詳しくは Microsoft の [.NET on Windows のライセンス情報](https://github.com/dotnet/core/blob/main/license-information-windows.md) を参照してください。

同梱コンポーネントの著作権表示とライセンス全文は [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) にまとめ、配布zipにも同梱しています。これらのライセンスは第三者コンポーネントにのみ適用され、AuraBack 本体の MIT ライセンスは変わりません。

天気データ: Weather data by [Open-Meteo.com](https://open-meteo.com/)（[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)）。Open-Meteo の無料APIは非商用利用向けです。商用利用する場合は [Open-Meteo の利用規約](https://open-meteo.com/en/terms) に従ってください。

Windows は Microsoft Corporation の商標です。本プロジェクトは非公式であり、Microsoft とは関係ありません。第三者の商標は各所有者に帰属します。
