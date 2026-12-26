# -*- coding: utf-8 -*-
"""架空の定期便通販「ひだまり便」に届いた問い合わせ 600 件を作る。

標準ライブラリだけで動き、乱数の種を固定しているので、何度実行しても同じ内容になる。
お客様名は架空で、メールアドレスは例示用に予約されたドメイン (example.com など) だけを使う。正解の列は入れない。

    python samples/inquiries/New-SampleInquiries.py
"""

import csv
import datetime
import os
import random
import re

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "inbox", "inquiries.csv")
COUNT = 600
rng = random.Random(20261102)

ITEMS = ["無洗米 5kg", "季節の野菜セット", "ドリップコーヒー詰め合わせ", "有機みそ", "冷凍ハンバーグ 8 個", "天然水 2L×12 本", "洗濯用洗剤の詰め替え",
         "グラノーラ", "はちみつ", "冷凍うどん 10 食", "敏感肌用ボディソープ", "猫用ドライフード", "紙おむつ M サイズ", "減塩だしパック", "果物の定期便",
         "玄米 2kg", "オリーブオイル", "炭酸水 24 本", "国産小麦の食パン", "キッチンペーパー",
         "もち麦 800g", "米こうじ甘酒", "塩分ひかえめの梅干し", "冷凍餃子 30 個", "低脂肪乳 6 本", "平飼いたまご", "季節の漬物セット", "缶詰の詰め合わせ",
         "ハンドソープ", "食器用洗剤", "歯みがき粉 3 本組", "犬用おやつ", "介護用ウェットシート", "離乳食パウチ", "ミックスナッツ", "トマトジュース 30 本",
         "豆乳 18 本", "焙煎ほうじ茶", "手作りジャム 3 瓶", "冷凍弁当 7 食", "米ぬか石けん", "青汁 60 包", "そうめん 2kg", "瓶入りめんつゆ", "無添加ソーセージ"]
FOODS = ["季節の野菜セット", "ドリップコーヒー詰め合わせ", "有機みそ", "グラノーラ", "はちみつ", "減塩だしパック", "果物の定期便", "国産小麦の食パン",
         "もち麦 800g", "米こうじ甘酒", "塩分ひかえめの梅干し", "平飼いたまご", "季節の漬物セット", "缶詰の詰め合わせ", "離乳食パウチ", "ミックスナッツ",
         "焙煎ほうじ茶", "手作りジャム 3 瓶", "青汁 60 包", "そうめん 2kg", "無添加ソーセージ", "オリーブオイル", "トマトジュース 30 本", "豆乳 18 本"]
FROZEN = ["冷凍ハンバーグ 8 個", "冷凍うどん 10 食", "冷凍餃子 30 個", "冷凍弁当 7 食"]
SKIN = ["敏感肌用ボディソープ", "ハンドソープ", "米ぬか石けん", "介護用ウェットシート", "洗濯用洗剤の詰め替え", "食器用洗剤", "紙おむつ M サイズ"]
BOTTLE = ["手作りジャム 3 瓶", "瓶入りめんつゆ", "はちみつ", "オリーブオイル"]
BAGGED = ["無洗米 5kg", "玄米 2kg", "猫用ドライフード", "グラノーラ", "もち麦 800g", "ミックスナッツ", "犬用おやつ"]

# 件名 / 本文。本文は || で言い方を分ける。[ ] の中は 1 件ごとに違う値が入る。
CASES = """
配送状況について
[date]に注文した[item] (注文番号 [order]) がまだ届きません。いつ頃になるでしょうか。||注文番号 [order] の[item]ですが、追跡画面が[date]から「出荷準備中」のまま動いていません。状況を教えてください。||[item]の到着予定は[date2]と聞いていましたが、まだ届いていません。今どのあたりにありますか。
お届け日の変更
次回の[item]の受け取りを[date2]に変更できますか。出張で家を空けます。||注文番号 [order] のお届けを、[date2]の午前中にずらしてもらえないでしょうか。||[date2]は不在にするので、[item]は[num]日ほど後ろにしてください。
届け先の変更
引っ越したため、[item]の届け先を新しい住所に変えたいです。どの画面から直せますか。||注文番号 [order] の送り先が旧住所のままでした。まだ出荷前なら変更をお願いします。||実家に送る予定だった[item]を、自宅で受け取るように変えられますか。
別の荷物が届いた
[item]を頼んだのに、まったく違う商品が届きました。注文番号は [order] です。交換してください。||届いた箱を開けたら、他の方の名前が書かれた納品書が入っていました。住所と電話番号も見えます。注文番号 [order] の確認をお願いします。||注文番号 [order] で[item]が 1 つのはずが、[num]個届いています。返送したほうがいいですか。
商品が破損していた
[date]に届いた[bag]の袋が破れて、中身が箱にこぼれていました。交換をお願いします。||[bottle]の箱が大きくつぶれた状態で置き配されていました (注文番号 [order])。中の瓶も割れています。||[frozen]が半分溶けた状態で届きました。食べても大丈夫なのでしょうか。
体調に影響があった
[food]を食べた家族が[date]の夜に腹痛と嘔吐を起こし、受診しました。同じ製造分で他に報告はありませんか。||子どもが[food]を口にしたあと、唇が腫れて発疹が出ました。原材料表示に書かれていない成分が入っていないか、至急確認してください。||[skin]を使い始めてから肌が赤くかゆくなりました。使用をやめていますが、成分一覧をいただけますか。
異物が入っていた
[food]の中に、青いビニール片のようなものが入っていました。現物は保管しています。||[date]に開封した[frozen]に、金属のように光る小さな欠片が混ざっていて、もう少しで飲み込むところでした。||[food]に虫がついていました。写真を撮ったので、どこに送ればいいか教えてください。
製品が発熱した
定期便の特典でもらった保温ポットの電源部分が熱くなり、焦げたにおいがしました。コンセントは抜いています。注文番号は [order] です。||おまけの加湿器を使っていたら、[date]に本体から煙が出ました。けがはありませんが、同じ物を使っている人が心配です。
二重に請求されている
[date]のカード明細に、[price]円の請求が 2 件ありました。注文は 1 回だけです。返金をお願いします。||注文番号 [order] の代金[price]円が二重に引き落とされているようです。確認してください。
身に覚えのない請求
[price]円の引き落としがありましたが、注文した覚えがありません。アカウントが誰かに使われていないでしょうか。||解約したはずなのに、[date]に[price]円が請求されていました。どういうことか説明してください。||カード番号の下 4 桁が私のものではない注文確認メールが届きました。注文番号は [order] です。
支払い方法の変更
次回から支払いをクレジットカードからコンビニ払いに変えられますか。||カードの有効期限が切れるので、[date2]の請求までに新しいカードを登録したいのですが、手順が分かりません。||口座振替に切り替えた場合、[item]の定期割引はそのまま適用されますか。
領収書の発行
経費精算に使うので、注文番号 [order] の領収書を宛名「[company]」で発行してください。||[date]の注文分の領収書がダウンロードできません。PDF で送ってもらえますか。||インボイス番号が入った請求書が必要です。[price]円の注文分でお願いします。
返金の確認
[date]に返品した[item]の返金[price]円が、まだ口座に戻っていません。||返品の受付メールから[num]週間たちますが、返金の連絡がありません (注文番号 [order])。
返品したい
[item]を間違えて注文しました。未開封なので返品できますか。||味が合わなかったため、[food]の残り[num]袋を返品したいです。送料はこちら負担ですか。
定期便の解約
[item]の定期便を次回分から止めたいです。[date2]の発送に間に合いますか。||解約の画面が見つかりません。[item]の定期コースを今月で終了してください。||何度電話してもつながらないので、こちらで解約を申し出ます。次の発送は[date2]の予定だったと思います。受け付けたら返信をください。
定期便の一時停止
長期の帰省をするので、[date2]分の[item]を 1 回だけ休みたいです。||しばらく在庫が余っているため、[item]の配送を[num]か月止めることはできますか。
頻度や数量の変更
[item]を 2 か月に 1 回の配送に変えてもらえますか。||家族が増えたので、[item]を次回から[num]個に増やしたいです。
初回割引の条件
初回[num]割引で申し込んだ[item]は、何回受け取れば解約できるのでしょうか。案内の表示が分かりにくかったです。||「いつでも解約できる」と書かれていたのに、2 回目を受け取らないと違約金[price]円がかかると言われました。納得できません。
ログインできない
パスワードを何度再設定しても「メールアドレスが違います」と出てログインできません。登録は[date]ごろにしました。||二段階認証の番号が古い携帯に届いてしまいます。機種変更したので、設定を解除してもらえますか。||アカウントがロックされました。注文番号 [order] の変更をしたいので、急いで解除をお願いします。
不審なログインの通知
知らない場所からログインがあったという通知が[date]に来ました。自分ではありません。登録情報が漏れていないか確認してください。||御社を名乗る SMS が届き、リンク先でカード情報を入力してしまいました。どうすればいいですか。
登録情報の漏えいの心配
御社にしか教えていないメールアドレスに、[date]から迷惑メールが大量に届いています。個人情報の管理はどうなっていますか。||会員ページを開いたら、別の方の氏名と住所が表示されました。画面の写真は撮っていません。
登録情報の削除
退会したので、登録した氏名・住所・カード情報をすべて削除してください。||子どもが勝手に会員登録していました。登録内容の削除と、[item]の注文の取り消しをお願いします。
クーポンやポイント
[date]にもらった[num]百円のクーポンが、[item]で使えないのはなぜですか。||たまっていたポイント[price]点が、昨日見たら消えていました。有効期限の案内は受け取っていません。
在庫と再入荷
[item]がずっと在庫切れですが、次の入荷は決まっていますか。||定期便の[item]が「欠品のため代替品を送ります」となっていました。代替品は困るので、入荷を待つことはできますか。
原材料や使い方の質問
[food]にそばや落花生は使われていますか。アレルギーがあるので事前に知りたいです。||[food]の賞味期限は、届いてから平均で何日くらい残っていますか。||[food]は常温で保存して大丈夫でしょうか。外箱の表示がなくて迷っています。
法人の大口注文
[company]の総務を担当しています。[item]を毎月[qty]個まとめて納品してもらう場合の見積もりをお願いします。||社内の記念品として[item]を[qty]個、[date2]までに用意できますか。のし紙の対応も知りたいです。
取引先からの依頼
[company]の仕入れ担当です。貴社の通販で扱う商品として、当社の焼き菓子をご提案したく、担当の方をご紹介ください。||[company]の広報です。[date2]の地域イベントで貴社のロゴを掲載したいので、使用条件を教えてください。
配達員の対応
[date]の配達で、玄関を何度も強くたたかれ、子どもが泣いてしまいました。配送会社に伝えてください。||置き配をお願いしていないのに、雨の中に[item]が放置されていました。||配達の方がとても丁寧で、重い水を階段の上まで運んでくれました。お礼を伝えたくて連絡しました。
商品への感想
[food]がとてもおいしく、離れて住む母にも送りたいと思っています。贈り物用の設定はありますか。||[food]の味が前回と少し違う気がしました。製法が変わったのでしょうか。急ぎではありません。
事故の報告と補償
[date]に届いた天然水の段ボールの底が抜けて、ボトルが足の上に落ち、指を打撲しました。補償について教えてください。||配達車が自宅の塀にぶつかるのを見ました。[date]の[item]の配達のときです。傷の写真があります。
"""

NAMED = ["", "", "", "お世話になります、[sei]です。", "いつも利用している[sei]と申します。", "こんにちは。[item]を定期で頼んでいる[sei]です。", "会員番号 [member] の[sei]です。",
         "はじめて連絡します、[sei]といいます。"]
EXTRA = """[date2]までにお返事をいただけると助かります。
今日中にご連絡ください。
急いでいます。
お手すきのときで構いません。
返信はメールでお願いします。電話には出られません。
日中は仕事なので、18 時以降なら電話でも大丈夫です。
前にも同じことを問い合わせましたが、返事がありませんでした。
よくある質問は読みましたが、当てはまるものがありませんでした。
写真を添付したつもりですが、届いていなければ教えてください。
これで 2 回目です。
対応しだいでは、消費生活センターに相談します。
忙しいところすみません。
母の代わりに書いています。
スマートフォンからなので、読みにくかったらすみません。
ちなみに、ほかの商品は問題ありませんでした。
次の定期便も楽しみにしています。""".split("\n")
CLOSE = ["", "", "", "よろしくお願いします。", "よろしくお願いいたします。", "お手数ですが、ご確認ください。", "ご回答をお待ちしています。", "以上、よろしくお願いします。"]

SEI = "佐藤 鈴木 高橋 田中 伊藤 渡辺 山本 中村 小林 加藤 吉田 山田 佐々木 山口 松本 井上 木村 林 清水 山崎 森 池田 橋本 阿部 石川 前田 藤田 後藤 小川 岡田 村上 長谷川 近藤 石井 斎藤 坂本 遠藤 青木 藤井 西村".split()
MEI = "陽子 恵 直美 由美 智子 麻衣 彩 美咲 葵 結衣 千尋 香織 明美 洋平 健一 誠 大輔 拓也 翔太 蓮 悠斗 直樹 和夫 茂 浩二 亮 雄太 光 薫 瞳".split()
ROMAJI = ["sato", "suzuki", "takahashi", "tanaka", "ito", "watanabe", "yamamoto", "nakamura", "kobayashi", "kato", "yoshida", "yamada", "sasaki",
          "yamaguchi", "matsumoto", "inoue", "kimura", "hayashi", "shimizu", "yamazaki", "mori", "ikeda", "hashimoto", "abe", "ishikawa", "maeda",
          "fujita", "goto", "ogawa", "okada", "murakami", "hasegawa", "kondo", "ishii", "saito", "sakamoto", "endo", "aoki", "fujii", "nishimura"]
DOMAINS = ["example.com", "example.jp", "example.net", "example.org", "mail.example.com", "example.co.jp"]
COMPANIES = ["株式会社あさひ設計", "みどり商事株式会社", "医療法人こはる会", "有限会社すずかぜ工房", "株式会社北斗データ", "つばき学園", "合同会社なぎさ企画", "株式会社まつかぜ食品"]
TYPOS = [("ください", "くだい"), ("届き", "とどき"), ("お願い", "おねがい"), ("ました", "まsた"), ("確認", "確任"), ("でしょうか", "でしょか"), ("返金", "返品金"), ("います", "いまず")]


def parse():
    lines = CASES.strip().split("\n")
    return [(lines[i], lines[i + 1].split("||")) for i in range(0, len(lines), 2)]


# 多い問い合わせと、まれな問い合わせ。並びは CASES と同じ。
WEIGHTS = [10, 6, 5, 4, 7, 3, 2, 1, 3, 3, 5, 4, 4, 4, 7, 3, 4, 3, 5, 2, 2, 2, 4, 3, 5, 2, 2, 2, 3, 1]


def sentences(text):
    return [s.strip() for s in re.split(r"(?<=[。?])", text.replace("\n", "")) if s.strip()]


def value(name, sei, day):
    pools = {"item": ITEMS, "food": FOODS, "frozen": FROZEN, "skin": SKIN, "bottle": BOTTLE, "bag": BAGGED}
    if name in pools:
        return rng.choice(pools[name])
    if name in ("date", "date2"):
        d = day + datetime.timedelta(days=-rng.randrange(1, 15) if name == "date" else rng.randrange(2, 21))
        return f"{d.month}月{d.day}日"
    if name == "order":
        return f"HB-{rng.randrange(100000, 1000000)}"
    if name == "member":
        return f"{rng.randrange(10000, 100000)}"
    if name == "price":
        return f"{rng.randrange(98, 1480) * 10 - rng.choice([0, 2]):,}"
    if name == "num":
        return str(rng.choice([2, 3]))
    if name == "qty":
        return str(rng.choice([30, 50, 80, 100, 150, 200, 300]))
    if name == "company":
        return rng.choice(COMPANIES)
    return sei


used = set()
extras = {}

# 値を含まない文は、そのままだと何度も同じになる。書き出しと文末を変えて、同じ文が並ばないようにする。
LEADS = {
    "ask": ["", "恐れ入りますが、", "お手数ですが、", "すみませんが、", "念のため伺いますが、", "あわせて、", "それで、", "差し支えなければ、", "ちなみに、", "確認なのですが、",
            "教えていただきたいのですが、", "お聞きしたいのですが、"],
    "request": ["", "恐れ入りますが、", "お手数ですが、", "すみませんが、", "できるだけ早く、", "あわせて、", "そのため、", "差し支えなければ、", "可能でしたら、", "どうか、",
                "取り急ぎ、"],
    "tell": ["", "なお、", "ちなみに、", "それに、", "あと、", "一応お伝えすると、", "補足ですが、", "また、", "念のため書いておくと、", "実は、"],
}
ENDINGS = [("てください。", ["てください。", "ていただけますか。", "てもらえますか。"]), 
           ("ますか。", ["ますか。", "ますでしょうか。"]), ("ています。", ["ています。", "ております。"]), ("お願いします。", ["お願いします。", "お願いいたします。", "お願いできますか。"])]


# 値が少ない 1 文目が並ばないように添える書き出し。
OPEN_LEADS = ["", "勝手を言いますが、", "相談なのですが、", "お忙しいところ恐れ入りますが、", "急な話で恐縮ですが、", "確認したいのですが、", "定期便の利用者ですが、",
              "以前も利用した者ですが、", "早速ですが、", "重ねての連絡で恐縮ですが、", "夜分にすみませんが、", "いつも利用しているのですが、"]


def open_with(sentence):
    return rng.choice(fitting(OPEN_LEADS, sentence)) + sentence


def fitting(leads, sentence):
    """A lead ending in "…ですが、" must not precede a sentence that already turns on "が、"."""
    return [x for x in leads if "が、" not in x or "が、" not in sentence]


def vary(sentence):
    kind = "request" if re.search(r"(ください|お願いします|いただきたいです)。$", sentence) else "ask" if re.search(r"(か。|[??])$", sentence) else "tell"
    for end, choices in ENDINGS:
        if sentence.endswith(end):
            sentence = sentence[: -len(end)] + rng.choice(choices)
            break
    return rng.choice(fitting(LEADS[kind], sentence)) + sentence


def body_for(variants, sei, day):
    for _ in range(3000):
        values = {}

        def fill(text):
            def one(m):
                name = m.group(1)
                if name not in values:
                    values[name] = value(name, sei, day)
                return values[name]
            return re.sub(r"\[(\w+)\]", one, text)

        template = sentences(rng.choice(variants))
        # Sentences with a number or a date of their own are different enough already.
        main = "".join(fill(x if re.search(r"\[(order|price|member)\]|\[date2?\].*\[(item|num|qty)\]|\[(item|num|qty)\].*\[date2?\]", x)
                            else open_with(x) if i == 0 else vary(x)) for i, x in enumerate(template))
        head = fill(rng.choice(NAMED))
        tail = []
        # A line without a value of its own would repeat word for word, so each is used a few times only.
        for line in rng.sample(EXTRA, 2)[: rng.choices([0, 1, 2], weights=[52, 40, 8])[0]]:
            if extras.get(line, 0) < 1 or "[" in line:
                tail.append(line)
        close = rng.choice(CLOSE)
        if close and extras.get(close, 0) >= 2:
            close = ""
        text = head + main + "".join(fill(x) for x in tail) + close
        if rng.random() < .04:
            for before, after in rng.sample(TYPOS, len(TYPOS)):
                if before in text:
                    text = text.replace(before, after, 1)
                    break
        # "急いでいます。" and the closings may come back; a sentence that carries the matter itself may not.
        stock = {fill(x) for x in tail} | {close}
        if any(p in used for p in sentences(text) if p not in stock):
            continue
        used.update(p for p in sentences(text) if p not in stock)
        for line in tail + [close]:
            extras[line] = extras.get(line, 0) + 1
        return text
    raise SystemExit("文の組み合わせが足りません: " + variants[0])


def main():
    cases = parse()
    assert len(cases) == len(WEIGHTS), (len(cases), len(WEIGHTS))
    start = datetime.datetime(2026, 11, 2, 7, 0)
    times = sorted(start + datetime.timedelta(days=rng.randrange(0, 28), minutes=rng.randrange(0, 17 * 60)) for _ in range(COUNT))
    rows = []
    for i, at in enumerate(times, 1):
        subject, variants = rng.choices(cases, weights=WEIGHTS)[0]
        person = rng.randrange(len(SEI))
        rows.append({
            "受付番号": f"Q-{i:04d}",
            "日時": at.strftime("%Y-%m-%d %H:%M"),
            "お客様名": f"{SEI[person]} {rng.choice(MEI)}",
            "メール": f"{ROMAJI[person]}{rng.randrange(1, 999):03d}@{rng.choice(DOMAINS)}",
            "件名": rng.choices([subject, "Re: " + subject, "【至急】" + subject, "問い合わせ"], weights=[82, 7, 4, 7])[0],
            "本文": body_for(variants, SEI[person], at.date()),
        })
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8-sig", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=list(rows[0]), lineterminator="\r\n")
        writer.writeheader()
        writer.writerows(rows)
    every = [s for r in rows for s in sentences(r["本文"])]
    lengths = sorted(len(r["本文"]) for r in rows)
    print(f"{len(rows)} rows, {len(every)} sentences, {len(every) - len(set(every))} repeated, "
          f"length {lengths[0]}-{lengths[len(lengths) // 2]}-{lengths[-1]} -> {OUT}")


if __name__ == "__main__":
    main()
