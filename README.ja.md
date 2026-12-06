# LiveSplit.TheRun.Races

[English](README.md) | 日本語

動作要件: LiveSplit 1.8.37以降

## LiveSplit向けTheRun.ggレースコンポーネント

### 使い方

[Releases](https://github.com/Okashi-sweets/LiveSplit.TheRun.Races/releases)からDLLをダウンロードし、Componentsフォルダに置いてください。

右クリックメニューの **therun.gg Races** からレースを選択するか、**Settings → Manage Racing Services... → therun.gg** からTwitchにログインすることで使えます。

カウントダウンや順位情報を表示するレイアウトコンポーネント（TheRun Race Information）もあります。

タイマー情報の送信にはこれまで通りTheRunコンポーネントが必要です。

### 設定

#### Sync timer to race countdown

レースのカウントダウンに合わせてオフセットを変更し、自動でタイマーを開始します（デフォルトはOFF）。

オフセットを設定しているタイマーを使用する場合はOFFにすることを推奨します。

**注意：** この設定をONにしてレース中にスプリットを保存すると、保存されたオフセットが上書きされる場合があります。
