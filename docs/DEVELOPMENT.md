# 開発・検証ガイド

LiveSplit 1.8.37 の標準レースメニューに TheRun の公開・受付中のレースを表示します。公開レースの詳細と作成ページは WebView2 で開きます。登録済みユーザーの参加を検出すると、レースウィンドウを閉じても同期を続けます。`Open Current Race` と標準の `New Race...` のどちらからも参加中のレースを再表示できます。

**Settings → Manage Racing Services… → therun.gg** で Twitch 認証とアカウント管理を行います。**Edit Layout → ＋ → Other → TheRun Race Information** で、カウントダウン、個人順位、参加状態を表示できます。未参加時とレース終了時は左右が空白になり、縦型の行の高さを維持します。

## ローカルテスト環境

公式 LiveSplit 1.8.37 の ZIP を `.test/LiveSplit_1.8.37.zip` に置き、リポジトリルートで PowerShell から実行します。必要な SDK は既存の .NET 8 と .NET Framework 4.8.1 の参照アセンブリです。

```powershell
./test/RaceTestServer/Start-LocalRaceTest.ps1
```

- 管理画面は **http://127.0.0.1:48650/**、専用 LiveSplit は `.test/Phase65/LiveSplit/LiveSplit.exe` です。ローカルサーバーだけなら `-NoLiveSplit -NoBrowser`、既に起動したサーバーへ専用 LiveSplit だけを起動するなら `-SkipBuild -NoServer -NoBrowser` を使います。サーバーを再起動するとメモリ上のレースは初期化されます。サーバーの PID とログは `.test/Phase65/server.pid`、`server.out`、`server.err` です。
- タイマーの右クリックから **TheRun Local Test Races → New Race...** を開きます。作成画面での認証は架空の `TestRunner`、既存レースを開く場合も同じ名前を使用します。レースページで Join、Ready と進み、管理画面の同じ部屋で **Start race** を押します。同期を変更する場所は **Settings → Manage Racing Services… → TheRun Local Test → Sync timer to race countdown** です。同期 ON の待機表示、開始・取消、画面を閉じた後の同期、LiveSplit だけ再起動した後の復元を確認できます。
- 順位は対戦相手のスプリット、予測完走タイム、完走タイムを管理画面から変更して確認します。チーム戦のフィクスチャでも個人順位を表示します。通信検証は **Disconnect WebSocket** で既存ソケットと再接続受付を止め、状態を変更してから **Allow reconnect** を押します。**Delay next event** は HTTP の状態更新を先に確定して、次のフレームだけを遅延させます。HTTP 遅延を 8 秒超にするとタイムアウトも試せます。
- ASP.NET Core は固定ポートの IPv4 ループバックにバインドします。レース一覧 `GET /active`、詳細 `GET /{raceId}`、架空セッション `GET /session` と、ルートの WebSocket `/?race={raceId}` がプラグイン用です。管理画面の `/state` のポーリングは HTTP カウンターから除外します。通常のイベントは `raceUpdate`・`participantUpdate` で、`message` や不明・重複・不正イベントも送れます。空テキストのハートビートは接続時刻からの経過時間付きでサーバーログに残ります。 [公式レース型](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/%28new-layout%29/races/races.types.ts) · [公式イベント処理](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/%28new-layout%29/races/hooks/use-race.ts)
- Ready の全員到達による自動開始、強制的な障害、Undo の状態遷移はこの環境の模擬動作です。**Reset room** は旧レースを中止し、新しい ID で作り直します。運用上のルールや本番バックエンドの内部処理は公式のものと同一とは限りません。
- `LocalRaceTest` ビルドの出力は `bin/LocalRaceTest/net481` で、バージョン文字列にも `-local` が付きます。専用ホストの設定、追跡ファイル、WebView2 プロファイルは専用フォルダに保存されます。模擬セッションの確認に実 Cookie、Twitch、API キーを使いません。起動スクリプトは専用コピーから本番の TheRun 走行送信コンポーネントと外部レースプロバイダーを外します。正式版は従来の `Release` 出力を使用し、コンパイル時に模擬認証・ループバック接続を除外します。

ローカルの実通信検証は、他のテストクライアントを閉じてから次を実行します。プロトコル、WebView2 と標準タイマー、別プロセスでの復元を確認します。ログは `.test/Phase65/Verification-*` に保存します。

```powershell
./test/RaceTestServer/Verify-LocalRaceTest.ps1
```

ハートビートを手動で測定するには参加を確定してレースページを閉じ、接続を維持したまま 9 分以上待ちます。管理画面と `server.out` で空テキストの受信を確認できます。CPU は LiveSplit プロセスの消費 CPU 時間を区間の実時間と論理 CPU 数で割り、メモリはワーキングセットを MiB で記録します。

## カウントダウンと順位

- `starting` の間は、公式の `startTime` を UTC に変換して PC の現在時刻との差を表示します。60 秒未満は `5.32`、60 秒以上は `1:25.32` のように小数 2 桁で表示します。更新は LiveSplit の標準周期で行われます。描画周期と PC の時計精度が表示精度に影響します。 [公式のレースタイマー](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/%28new-layout%29/races/%5Brace%5D/race-timer.tsx)
- 開始待ちは `Status` と `Participants` を3秒ごとに切り替えます。時刻指定開始ではローカル時刻の `Countdown at` が加わります。カウントダウン中は `Starting in` に小数第2位まで表示し、60秒以上は分・秒表記にします。予定時刻に達すると右側に `GO!` を1秒間表示します。途中接続・復元時や切断中は過去の開始を通知せず、変更・取消は最新のレース状態に従います。
- `Place` は公式 Standings の比較規則を判定可能な参加者に適用した1始まりの順位です。`2nd / 5 (8)` の分母は比較に使った人数、括弧内は受信済みの参加者一覧の人数です。完走タイムのある参加者と棄権者は比較に含み、退出者は参加者一覧から除きます。チームレースでも個人順位を使用します。確定前の完走は `Unconfirmed` と暫定順位を交互に表示し、Confirm 後は順位を常時表示します。自分の走行データが不足している場合は `Awaiting Live Data` を表示し、開始から10秒後に `Not Connected` へ切り替わります。 [公式比較関数](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/%28new-layout%29/races/%5Brace%5D/sort-race-participants.ts)
- 終了後の `Result` は確定順位または `DNF` を表示します。追跡終了後も表示をメモリに保持し、Start・Reset・別レース参加・アカウント変更・サービス無効化・LiveSplit 終了で消去します。確定データが不足する場合は空欄です。
- 比較は完走タイム、棄権、ライブデータ有無、開始前走行、602 カテゴリー、予測タイム、スプリット、参加日時の公式分岐に従います。公式の進捗率補間は順位比較に使われていません。比較結果が循環する組み合わせでは、C# の安定マージソートとブラウザーの並べ方で順序が異なる場合があります。双方が予定より 60 秒超早い走行は同値とし、元の順序を維持します。
- 順位計算はスナップショットや順位に関係するフィールドが変化したときだけ実行します。描画はキャッシュした順位と現在時刻を参照します。通信切断・復元中は `Reconnecting...` を表示します。追加の HTTP 通信や WebSocket 接続はありません。

表示ロジックは `RaceDisplay.cs`、順位比較は `RaceStandings.cs`、順位に関係する更新の判定は `RaceState.cs` にあります。`RaceSession.cs` が同期結果を反映し、`RaceInformationComponent.cs` が LiveSplit 標準の `InfoTextComponent` で描画します。

## 標準タイマーとの同期

- **Sync timer to race countdown** は既定で OFF です。ON で参加が確定すると、停止中の標準 **Timer**・**Detailed Timer** は `Run.Offset` から部屋の負の待機時間を表示します。Ready 後は、開始予定時刻までの残り時間を Offset に設定してから `TimerModel.Start()` で開始します。対応する部屋設定は最大60秒です。 [LiveSplit TimerModel](https://github.com/LiveSplit/LiveSplit/blob/1.8.37/src/LiveSplit.Core/Model/TimerModel.cs) · [標準 Timer の表示](https://github.com/LiveSplit/LiveSplit.Timer/blob/e093dd83a467b751683c5f29ffec1f142e63268b/src/LiveSplit.Timer/UI/Components/Timer.cs#L254)
- レース時刻には LiveSplit の `TimeStamp.CurrentDateTime` を使います。NTP 未同期時はシステム UTC です。開始後の内部タイマーは LiveSplit の単調時計に従い、Game Time は LiveSplit とオートスプリッターに従います。 [LiveSplit TimeStamp](https://github.com/LiveSplit/LiveSplit/blob/1.8.37/src/LiveSplit.Core/Model/TimeStamp.cs)
- 退出、終了、同期 OFF、サービス無効化、LiveSplit 終了時は、変更した Run の Offset がプラグインの最後の設定値と同じ場合に元へ戻します。同期中の標準保存では負の Offset がファイルに残り得ます。保存済みの値は **Edit Splits → Start Timer at** で修正できます。 [XMLRunSaver](https://github.com/LiveSplit/LiveSplit/blob/1.8.37/src/LiveSplit.Core/Model/RunSavers/XMLRunSaver.cs)
- カウントダウンの取消やレース中止を受けても、走行を止める操作はユーザーが行います。待機状態に戻った後に手動 Reset すると、停止表示はその部屋の負の Offset になります。同じカウントダウンで自動再開することはありません。Collector の送信は「テストレースでの手動確認」 を参照してください。

## レース同期と再起動時の復元

- 公式詳細の `GET https://races.therun.gg/{raceId}` は `result` オブジェクトを返します。レース状態、名称・ゲーム・カテゴリー、参加者数、開始・終了時刻、チーム設定を保持します。参加者は `user` で管理し、個人状態、タイム、参加・完走・Confirm・棄権時刻、失格理由、`liveData` を保持します。認証情報なしで標準の `HttpClient` を使います。 [詳細 API](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/src/lib/races.ts) · [レースと参加者の型](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/%28new-layout%29/races/races.types.ts)
- `wss://ws.therun.gg/?race={raceId}` に `ClientWebSocket` で接続します。公式の `{ "type": "raceUpdate" | "participantUpdate", "data": { "raceId": "…", … } }` を処理し、部分更新を既存状態にマージします。初期詳細の取得中に受け取った更新は、詳細を適用した後に再適用します。参加者の `unjoined` は一覧からの削除、レース全体の `finished` と `aborted` は追跡終了として扱います。 [公式 WebSocket](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/src/components/websocket/use-reconnect-websocket.ts) · [公式のイベント処理](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/%28new-layout%29/races/hooks/use-race.ts)
- WebView2 の URL 変更からレース ID を読み取ります。作成フォームから詳細に移る場合や、Next.js のページ内遷移も対象です。プラグイン独自の接続は同時に 1 本です。閲覧中に別のレースを開くと、参加確認後に次のページへ監視を切り替えます。参加確定後はそのレースを優先します。公式ページが使う通信はそのまま動作するため、表示中は公式ページとプラグインそれぞれの接続が存在し得ます。 [WebView2 の SourceChanged イベント](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2.sourcechanged)
- 未参加でウィンドウを閉じると接続を解放します。登録ユーザーの参加が不明な場合は遅れて届くイベントを短く待ち、必要に応じて最大 1 回の詳細確認を行います。参加中は詳細を閉じても同期を維持し、個人の完走・Confirm・棄権の後も全体が終了するまで追跡します。全体終了、自分の退出、正常な詳細で自分が参加していないと確定した場合、または登録アカウントが変わった場合に追跡を止めます。公式ページは開いたまま利用できます。
- 接続・詳細取得のタイムアウトは各 8 秒です。再接続は 1・2・4・8・10 秒、その後は 20・40・最大 60 秒で試行します。接続後に詳細を再取得し、詳細取得の失敗も段階的に待機します。ハートビートは接続中 9 分ごとの空テキストです。安定接続中は詳細を定期取得しません。参加中は公開一覧の新規取得を止め、追跡終了後に従来の 30 秒キャッシュと障害時の 60 秒以上の間隔で再開します。 [公式の再接続とハートビート](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/src/components/websocket/use-reconnect-websocket.ts)
- 参加確定時に `LiveSplit.exe` と同じフォルダの `TheRunRaceTracking.json` を原子的に書き換えます。内容は `raceId` と `username` です。LiveSplit 標準設定は終了時保存のため、参加記録はクラッシュ時にも読み出せる独立したファイルです。起動時は記録がある場合だけ公開 API と WebSocket で復元し、通信障害中は記録を維持します。終了・退出・公式 404 で記録を削除します。復元は現在の登録ユーザー名と保存済みユーザー名が一致する場合に限り、セッション照会は行いません。登録名がない場合は復元しません。

同期処理は `RaceSync.cs`、レースと参加者のマージは `RaceState.cs`、ウィンドウ・メニュー・レイアウト間の管理は `RaceSession.cs`、永続化は `RaceTrackingStore.cs` にあります。`RaceWindow.cs`、`TheRunRaceProvider.cs`、`RaceInformationComponent.cs` はそれぞれの入口です。

## アカウントとセッション

- ログインには TheRun の公式レース一覧にある Twitch リンクを使います。WebView2 が公式の `/api` から戻ったとき、`CookieManager` で `therun.gg` の `session_id` を読み、公式セッション API の `result.data.username` を確認して登録します。有効なセッションがあるときは既存のアカウントを確認できます。 [公式 OAuth リンク](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/src/components/twitch/twitch-oauth.ts) · [公式コールバックと Cookie](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/api/after-login-redirect.ts)
- セッション確認は、公式 `GET https://6ob8kz9k4g.execute-api.eu-west-1.amazonaws.com/session?id={sessionId}&returnUser=true` への HTTPS リクエストです。ログイン操作、レース詳細・作成を開くとき、OAuth から戻ったときに限ります。設定画面の表示、起動、一覧取得、レイアウト描画ではセッション API を呼びません。同一セッションの処理は共有し、直近の結果を 15 秒間再利用します。タイムアウトは 8 秒です。 [公式セッション取得処理](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/src/lib/get-session-data.ts)
- 公式 Cookie はホスト限定、`Path=/`、30 日間です。`session_id` は `HttpOnly`、公式 HTTPS 応答では両 Cookie が `Secure` です。Cookie の保存は共通 WebView2 プロファイルに任せ、プラグインは LiveSplit 標準の `settings.cfg` にユーザー名だけを追加します。表示名は登録情報です。Cookie がない場合や明示的な失効では登録情報を解除します。一時的な通信障害の場合は登録情報と Cookie を保持します。未登録でレース詳細・作成を選択したときはログイン確認を出し、認証成功後に元のページへ移動します。
- **Log out** は WebView2 内で公式 `POST /api/logout` を使います。専用プロファイルに残る TheRun の `session_id`、`has_session` と Twitch ドメインの Cookie を消去し、登録名を解除します。認証切れの復旧では TheRun の Cookie を消去します。完了したアカウント操作は設定ダイアログの Cancel 後も有効です。同期チェックボックスには設定の OK・Cancel が適用されます。 [公式ログアウト処理](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/api/logout/route.ts)

主な変更ファイルは、設定表示と保存の `TheRunSettings.cs`、登録管理の `TheRunAccount.cs`、セッション確認の `SessionClient.cs`、公式 Cookie・OAuth リンクを扱う `TheRunBrowserSession.cs`、レースと認証のウィンドウを連携する `RaceWindow.cs`・`RaceWindow.Account.cs`・`RaceSession.cs`・`TheRunRaceProvider.cs` です。既存の `test/Phase2Verification` にセッションと WebView2 の検証を追加しました。

## ビルドと配置

Windows、.NET 8 SDK、.NET Framework 4.8.1 の参照アセンブリを使用します。[LiveSplit 1.8.37 の公式リリース](https://github.com/LiveSplit/LiveSplit/releases/tag/1.8.37)を `.test/LiveSplit_1.8.37` に展開します。別の参照元は `LiveSplitDir` MSBuild プロパティで指定できます。Developer Pack が未導入の場合は、[Microsoft の参照アセンブリパッケージ](https://www.nuget.org/packages/Microsoft.NETFramework.ReferenceAssemblies.net481/1.0.3)を `.test/net481` に展開して使用できます。

```powershell
Expand-Archive .test/LiveSplit_1.8.37.zip .test/LiveSplit_1.8.37
$project = 'src/LiveSplit.TheRun.Races/LiveSplit.TheRun.Races.csproj'
dotnet restore $project
dotnet build $project -c Release --no-restore
dotnet build $project -c Diagnostic --no-restore
dotnet build $project -c LocalRaceTest --no-restore
```

出力先は `src/LiveSplit.TheRun.Races/bin/<構成>/net481` です。公式 LiveSplit 1.8.37 の `Components/` に Release の `LiveSplit.TheRun.Races.dll` を配置します。Beta 1.0 の配布物は、この DLL と MIT の権利表示をまとめた `LICENSE.txt` です。

公式 LiveSplit 1.8.37 の `Components/` にある WebView2 SDK **1.0.2420.47** と、`Components/runtimes/` のネイティブローダーを使用します。Evergreen WebView2 Runtime の初期化に失敗した場合はレースウィンドウにエラーを表示します。公式 ZIP の新規コピーに配置してください。 [Runtime の配布](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution)

## API と公式ページ

- `GET https://races.therun.gg/active` の `{ "result": [...] }` を使用します。`status` が `pending` かつ `visible` が真のレースを、パスワードの有無にかかわらず表示します。`raceId`、ゲーム表示名、カテゴリー表示名、`customName`、`participantCount` を LiveSplit の `IRaceInfo` に割り当てます。 [TheRun の一覧取得](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/src/lib/races.ts) · [レスポンス型](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/%28new-layout%29/races/races.types.ts)
- LiveSplit 1.8.37 はレースメニューの構築時とプロバイダー項目へのマウスホバー時に更新を要求します。共有 `HttpClient` で一度に 1 件を非同期取得し、タイムアウトは 8 秒です。成功後は 30 秒間キャッシュを使います。失敗後は前回成功の一覧を維持し、60 秒以上経過してから次の更新要求に応じます。サーバーがより長い `Retry-After` を返した場合はその期間を使います。 [LiveSplit の更新呼び出し](https://github.com/LiveSplit/LiveSplit/blob/1.8.37/src/LiveSplit.View/View/TimerForm.cs)
- 公式フロントエンドの詳細ページは `/races/{raceId}`、作成ページは `/races/create` です。Join・作成・パスワード入力は公式ページで行います。 [公式ルート](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/%28new-layout%29/races/RACES.md) · [作成ページの認可](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/%28new-layout%29/races/create/page.tsx)
- 全レースウィンドウのプロファイルは `%LOCALAPPDATA%\LiveSplit.TheRun.Races\OfficialSite\WebView2` を使用します。Cookie は WebView2 が保存します。TheRun と Twitch の HTTPS ナビゲーションと同プロファイルのポップアップを扱います。 [WebView2 のプロファイル](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/user-data-folder) · [TheRun の Twitch OAuth](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/src/components/twitch/twitch-oauth.ts)

## 検証

`dotnet build test/Phase2Verification/Phase2Verification.csproj -c Release` で検証プログラムをビルドします。公式 ZIP を別の `.test` フォルダに展開して上記のファイルを配置し、`Phase2Verification.exe` と、`Phase2Verification.exe.config` に名前を変えた公式の `LiveSplit.exe.config` をそのフォルダに置きます。同じテストフォルダで各モードを実行します。

| モード | 確認項目 |
| --- | --- |
| `api` | 一覧・セッション・詳細の解析と更新間隔、UTC カウントダウンと GO! の境界、共通順位フィクスチャ |
| `api-live` | プラグインの HTTP クライアントによる実 API 取得。公開・受付中のレースがあるときに実行 |
| `initial`、`restart` | 両 Factory、アカウント UI、同期設定の OK・Cancel と登録名のプロセス間保存、レイアウト、標準タイマー操作 |
| `web`、`web-restart` | WebView2 の初期化と破棄、ポップアップ、隔離プロファイルに置いた検証用 Cookie の再開・再起動後の保持 |
| `web-failure` | Runtime を初期化できないときの画面と LiveSplit の継続動作 |
| `account` | 模擬の OAuth 復帰、Cookie 読み取り、API による登録、取消、失効からの復旧、通信障害、ログアウトと再ログイン |
| `tracking` | 模擬 WebSocket と HTTP による参加・Undo、順位変動、カウントダウンと GO!、行高とタイマーの維持、閉じる直前の参加、再接続と復元 |
| `tracking-save`、`tracking-restore` | 別プロセス間での参加記録の保存と復元、復元後の `aborted` の反映 |
| `timer-sync` | LiveSplit 1.8.37 と模擬レースで、標準タイマーの時刻、開始と取消、手動操作、再接続、標準保存時の Offset を確認 |
| `waiting-layout` | 模擬レースの待機表示、複数 Timer・Detailed Timer、縦横の描画比較、Edit Layout と Layout Settings、標準 XML の保存互換性 |
| `waiting-layout-stock` | 別の公式 ZIP 環境で、`waiting-layout` が保存した `waiting-layout.lsl` をプラグイン DLL なしで読み込み |
| `live` | 実 API からのメニュー生成、未登録時のログイン確認（No で追跡なし、Yes で公式 Twitch 認証へ遷移） |
| `standings-live` | `THERUN_VERIFICATION_RACE_ID` に指定した公開レースの API／WebSocket と公式 Standings の表示順を比較し、イベントを受動観測 |

WebView2 を含む検証では、`WEBVIEW2_USER_DATA_FOLDER` にテスト用の空フォルダの絶対パスを指定します。`web` と `web-restart` は同じパスを使います。`web-failure` は、テストプロセスの `WEBVIEW2_BROWSER_EXECUTABLE_FOLDER` に Runtime を含まないフォルダを指定して実行します。

`initial` と `restart`、`tracking-save` と `tracking-restore` は各ペアで同じ検証フォルダを使います。`timer-sync` と `waiting-layout` は公式 ZIP の新しいコピーをそれぞれ用意し、通常表示で実行します。

Node.js 22.19 で、C# の `api` テストと同じ `StandingsFixtures.json` を公式 TypeScript に入力できます。次のパスには公式フロントエンドのチェックアウトを指定します。

```powershell
node test/Phase2Verification/compare-standings.cjs .test/source/therun-frontend-3f714cad4c021e374fc87976df9a902f50ef0ae6
```

### 実アカウントでの手動確認

1. テスト用の `LiveSplit.exe` を起動し、**Settings → Manage Racing Services… → therun.gg → Log in with Twitch** を押します。認証情報と二段階認証は Twitch の画面で入力します。TheRun に戻った後、認証ウィンドウが閉じ、設定画面に登録名が出ることを確認します。
2. 設定画面を閉じ、レース詳細または **New Race...** を開きます。再ログインを要求されずに詳細や作成フォームが開くことを確認します。LiveSplit を終了して起動し直し、登録名と公式ページのセッションが保持されていることも確認します。
3. **Log out** の後は `Account: Not logged in` に戻ります。レース選択と **New Race...** でログイン確認が出ること、No ではウィンドウも追跡も開始しないことを確認します。Yes で Twitch の認証画面へ進み、別のアカウントで認証すると登録名が更新され、元のページが開くことを確認します。

### テストレースでの手動確認

1. テスト用 LiveSplit でアカウントを登録し、**TheRun Race Information** をレイアウトに追加します。非公開のテスト枠で **New Race...** から詳細ページまで進みます。確認した公式の一般作成フォームには、参加を制限する **Password** 欄があります。公開一覧への掲載は公式の `visible` に従います。 [公式作成フォーム](https://github.com/therungg/therun-frontend/blob/3f714cad4c021e374fc87976df9a902f50ef0ae6/app/%28new-layout%29/races/create/create-race.tsx)
2. **Sync timer to race countdown** を ON にし、30 秒の部屋で Join、Ready の順に操作します。既存の Timer または Detailed Timer が `-30.00` で停止し、公式ページでカウントダウンを開始すると負の残り時間から進み、公式ページとほぼ同時にゼロになることを確認します。公式ページと標準タイマーを同じ画面に入れて録画すると、描画上の誤差を確認できます。
3. 開始前にカウントダウンを取り消し、標準タイマーがそのまま進むことを確認します。手動 Reset 後は負の待機時間へ戻り、新しいカウントダウンから通常の Split 操作ができることを確認します。レース中止・通信切断でも走行は継続し、開始後に LiveSplit を再起動した場合はレース表示が復元されます。
4. 参加中にページを閉じ、右クリックの **Open Current Race** から再表示します。終了時はメニューが通常一覧に戻り、確定した結果はレイアウトに残ります。退出時はレイアウトが空欄に戻ります。同期中に別名保存したスプリットには一時 Offset が記録され、退出後の Run では元の Offset が復元されることを確認します。
5. 公式走行送信と併用する場合は、通常使用している公式コンポーネントと実ゲーム用オートスプリッターを専用の LiveSplit に設定し、正規のテストレースで自分の走行を行います。同期 ON で負の Real Time からの開始と開始前取消、再開後の Split・Undo Split・Skip Split、ロード中の Game Time 停止を確認します。公式ページで走行の扱いを確認し、同期 OFF でも通常の自動 Start・Split・Reset と走行送信を確認します。

## 参照元

LiveSplit 1.8.37 と TheRun 公式フロントエンドの MIT 表記、および WebView2 SDK のライセンス・通知を同梱しています。 [LiveSplit 公式ソース](https://github.com/LiveSplit/LiveSplit/tree/1.8.37) · [TheRun 公式ソース](https://github.com/therungg/therun-frontend/tree/3f714cad4c021e374fc87976df9a902f50ef0ae6) · [第三者ライセンス](../THIRD-PARTY-NOTICES.txt)
