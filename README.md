# highway-access-mcp

住所（や自宅）から行きやすい高速道路の IC を探し、IC までの一般道の道順を返す、ローカル用の MCP サーバー（stdio）。
高速道路の区間の料金・時間は [nexco-mcp](https://github.com/hiyuki2578/nexco-mcp) の `search_highway_route` で調べる前提で、このサーバーは「家から IC まで」「IC から目的地まで」を受け持つ。返す IC の名前は `search_highway_route` にそのまま渡せる。

> [!IMPORTANT]
> **非公式**のツールです。NEXCO 各社・国土地理院・OSRM とは関係がありません。
> IC の一覧は NEXCO 西日本・中日本のサイトが読み込むデータを使っているので、サイトが改修されると動かなくなることがあります。
> 一般道の時間は OpenStreetMap の道路データから OSRM が計算したもので、渋滞や信号待ちは入りません。

## ツール

| ツール | 内容 |
|---|---|
| `find_access_ics` | 地点（省略すると自宅）から行きやすい IC を、一般道の所要時間の短い順に返す。`toward`（向かう先）を渡すと、IC から向かう先までの高速道路の時間を直線距離から見積もって足し、合計の短い順に並べる。OSRM が実際に選んだ経路の入口・出口の IC も返す。`mode=exit` なら高速を降りる IC（IC → 地点）を探す |
| `get_drive_directions` | 車の道順（曲がる場所と道路名）。`to` が IC なら IC の入口まで、`from` が IC なら IC の出口を降りたところから |

地点は次のどれでも指定できる。

- 住所（[国土地理院の住所検索](https://msearch.gsi.go.jp/address-search/AddressSearch?q=東京都千代田区) で緯度・経度にする）
- `緯度,経度`（例: `35.681236,139.767125`）
- `自宅`（環境変数 `HIGHWAY_ACCESS_HOME`）
- `〇〇IC`・`〇〇インター`（IC の名前。同じ名前の IC が複数あると候補を返す）

`find_access_ics` の返す値:

| 項目 | 内容 |
|---|---|
| `name` / `road` / `company` | IC の名前（`search_highway_route` に渡す名前）、道路、管轄の会社 |
| `note` | 出入りできる方向の制限など（ハーフ IC は向かう向きに乗れるか確かめる） |
| `local_minutes` / `local_km` | 一般道の所要時間（渋滞なし）と距離 |
| `local_estimated` | OSRM で一般道の区間を切り出せず、直線距離から見積もった値のとき `true` |
| `highway_minutes_estimate` / `total_minutes_estimate` | `toward` を渡したときの、高速道路の区間の目安（直線距離の 1.25 倍を時速 85 km）と合計。比べるためだけの値 |
| `favorite` | いつも使う IC（`HIGHWAY_ACCESS_FAVORITE_ICS`） |

### しくみ

- IC の座標と管轄の会社は NEXCO 中日本のドライブコンパスの IC 一覧、名前と注意書きは NEXCO 西日本の「高速料金・ルート検索」の IC 一覧から読み、名前と道路で突き合わせる（12 時間覚えておく）。一般道や無料になった旧有料道路の出入口は除く。
- 候補は直線距離で近い IC（返す数 + 3 件、最大 10 件）と、いつも使う IC（60 km 以内）。それぞれ OSRM で一般道の経路を調べる。
- IC の座標は IC の中心なので、そこまでの経路は本線やランプに乗ってしまうことがある（流山 IC から常磐道に乗って柏 IC で降りるなど）。経路が最初に高速道路に入る地点で切り、そこが目的の IC なら手前までを一般道の区間とする。
  別の IC から入ってしまうときは、逆向きの経路（IC → 地点）で IC から一般道に出る地点や出口のランプを降りた地点を求め、そこまで（そこから）の経路を引き直す。それでもだめなら直線距離から見積もる（`local_estimated`）。
- OSRM の公開サーバー（router.project-osrm.org）は 1 秒に 1 回までの決まりなので、間を空けて呼ぶ。候補が 8 件なら 10 秒ほどかかる。

## 使い方

[mise](https://mise.jdx.dev/) で .NET 10 を入れて、単一バイナリを作る。

```bash
mise run publish
```

Claude Code に登録する。自宅は住所でも書けるが、`緯度,経度` にしておくと住所を外に送らずに済む。

```bash
claude mcp add --scope user highway-access \
  -e HIGHWAY_ACCESS_HOME="35.681236,139.767125" \
  -e HIGHWAY_ACCESS_FAVORITE_ICS="柏" \
  -- "$PWD/dist/highway-access-mcp"
```

| 環境変数 | 内容 |
|---|---|
| `HIGHWAY_ACCESS_HOME` | 自宅（`緯度,経度` か住所） |
| `HIGHWAY_ACCESS_FAVORITE_ICS` | いつも使う IC（カンマ区切り）。近くなくても候補に入れる |
| `HIGHWAY_ACCESS_EXCLUDE_ICS` | 使わない IC（カンマ区切り） |
| `OSRM_BASE_URL` | OSRM の接続先（自前のサーバーを使うとき。既定は `https://router.project-osrm.org/`） |

OSRM の公開サーバーは TLS 1.3 だけを受け付けるので、macOS では .NET の TLS に Network.framework を使う設定（`System.Net.Security.UseNetworkFramework`）を入れてある。

## ライセンス

MIT。地図データは © OpenStreetMap contributors（ODbL）、住所検索は国土地理院。
