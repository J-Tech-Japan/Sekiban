# DCB テンプレート 11.0.1

Sekiban DCB 11.0.1 用の 5 つのスターターテンプレートです。生成されるプロジェクトは 11.0.1 のパッケージと Orleans 10.4.2 を参照し、net10.0 を対象にします。このノートは、テンプレート 10.25.1 からの変更をまとめたものです。

## 含まれるライブラリの変更

- 11.0.1: `ResultBox` を使うのは WithResult の表面だけになりました。WithResult テンプレート（`Sekiban.Dcb.Orleans`）は引き続き `ResultBox` を使い、`ResultBoxes` 0.4.1 を参照します。WithoutResult と Decider のテンプレート（`Sekiban.Dcb.Orleans.WithoutResult`、`.WithoutResult.Aws`、`.Decider`、`.Decider.Aws`）は `ResultBox` を使わず、`ResultBoxes` も参照しなくなりました。11.0.1 のライブラリのリリースノートと、移行ガイド `docs/dcb_llm_ja/24_migrating_to_11.md` を見てください。

## テンプレートの変更

5 つのテンプレートから生成したアプリを、機能ごとに動かして見つけた問題を直しました。ドメインと API の修正の多くは、対応する `internalUsages` のサンプルにも入れています。

- **学生と教室（すべてのテンプレート）。** 作られていない教室への登録や、作られていない学生の登録は、イベントを書いたり型変換のエラーになったりせず、拒否されます（"ClassRoom does not exist"、"Student does not exist"）。`GET /api/students/{id}` と `/api/classrooms/{id}` は、存在しない id に 404 を返し、教室は具体的なペイロードを返します。教室の作成では Name（1〜100 文字）と MaxStudents（1〜100）を検証します。
- **エラー。** すべてのテンプレートで、1 未満の `pageNumber`/`pageSize` や、解釈できない `waitForSortableUniqueId` は 400 を返し、コマンドが失敗したときは、Blazor と WebNext のクライアントがサーバーのエラーメッセージを表示します（409 の競合では、再読み込みして再試行するよう案内します）。WithoutResult と Decider のテンプレートでは、検証エラーは 500 ではなく、プロパティごとの `errors` を持つ 400 の ProblemDetails を返します。
- **プロジェクションの管理ルート（Development）。** 登録されていないプロジェクター名には、失敗を記録し続ける grain を起動せず、404 を返します。
- **ローカルのデータ。** Orleans、WithoutResult、Decider の AppHost は Postgres と Azurite のデータを名前付きボリュームに置くので、AppHost を再起動してもデータが残ります。生成したアプリごとに UserSecretsId が付きます。AWS テンプレートは意図して毎回作り直します。AWS テンプレートでは、Development でローカルのエミュレーターを指しているとき、ApiService が S3 のスナップショット用バケットを作るので、ローカルでもスナップショットの退避が動きます。
- **CLI（Orleans、WithoutResult、Decider）。** `-P` は常に `--profile` で、プロジェクターの指定は `-p, --projector` です。エラーは標準エラーに出して終了コード 1 で終わります。イベントのキャッシュは接続ごとに分けます。キャッシュのフォルダー名は接続全体の鍵付きハッシュ（HMAC）で、秘密情報は名前に出ず、パスワードが変わると別のキャッシュになります。接続は伏せ字で表示します。`save` のファイル名にプロジェクターのバージョンが入ります。`delete` と `cache-clear` は `--yes` を受け付けます。`-d sqlite --sqlite-path <file>` で SQLite のイベントストアを読めます。生成した CLI ごとに UserSecretsId が付きます。
- **Decider と Decider.Aws。** Decider.Aws の会議室のドメインを Decider と同じにしました。会議室の作成と更新は管理者だけです。予約の取消と仮押さえは、主催者か管理者だけができ、操作するユーザーはトークンから取ります。それ以外は 403 です。却下と承認の判断は、その承認を待っている仮押さえ中の予約にだけ適用し、確定や却下と一緒に 1 回で記録します。取消は、保留中の承認依頼も取り下げます。状態が変わったプロジェクターはバージョンを上げたので、それらのプロジェクションは作り直されます。リフレッシュトークンには、ローテーション後 60 秒の猶予があります。WebNext は zod 4.6.7 を使います。

## 既存のプロジェクト

テンプレートのパッケージを更新しても、生成済みのプロジェクトは変わりません。10.x のテンプレートで作ったプロジェクトを 11.0.1 に上げるときは、ほかのアプリと同じく移行ガイドに従ってください。Orleans（WithResult）テンプレートで作った場合は、Domain プロジェクトの `ResultBoxes` も 0.4.1 に上げてください。そのままだと NuGet がパッケージのダウングレード（NU1605）を報告します。上のテンプレートの修正は自動では入りません。必要なものは、新しく生成したプロジェクトと見比べて取り込んでください。
