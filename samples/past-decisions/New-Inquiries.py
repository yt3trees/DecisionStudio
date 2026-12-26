"""Writes inquiries.csv: made-up support inquiries that people already sorted.

Every name of a product or company is invented. A few rows are sorted differently from
the rest on purpose, as people do. Run: python New-Inquiries.py
"""
import csv
import datetime
import random
from pathlib import Path

rng = random.Random(7)
NOISE = 0.04

SERVICES = ["勤怠の画面", "経費の申請", "受注一覧", "在庫の照会", "請求書の発行", "予約の受付", "会員ページ",
            "帳票の出力", "通知メール", "スマホアプリ", "ログイン画面", "検索機能", "月次の集計", "取り込み機能"]
WHO = ["", "", "営業の担当です。", "経理です。", "店舗の者です。", "倉庫のチームです。", "受付を担当しています。", "新しく入った者です。"]
HELLO = ["", "お世話になります。", "お疲れさまです。", "いつもありがとうございます。", "突然すみません。", "失礼します。"]
SINCE = ["今朝から", "先ほどから", "昨日の夕方から", "1 時間ほど前から", "更新のあとから", "月曜の朝から", "お昼過ぎから"]
SOON = ["本日中に締めなければなりません。", "お客様を待たせています。", "至急お願いします。", "午後の出荷に間に合わせたいです。",
        "部署の全員が止まっています。", "このままだと支払いが遅れます。", "代わりの方法がありません。", ""]
LATER = ["お手すきのときにお願いします。", "急ぎではありません。", "来週中に分かれば助かります。", "今のところ困ってはいません。",
         "念のためご連絡しました。", "次の打ち合わせまでで大丈夫です。", "", ""]
END = ["", "よろしくお願いします。", "以上です。", "ご確認ください。", "お返事お待ちしています。"]
THANKS_END = ["", "返信は不要です。", "ご返信には及びません。", "取り急ぎご報告まで。", "こちらで完結しています。"]

URGENT = [
    ("不具合", ["{since}{service}が開けず、エラーの画面になります。", "{service}で保存を押すと、入力した内容が消えてしまいます。",
              "{since}{service}の金額が二重に計上されています。", "{service}が真っ白のまま進みません。"]),
    ("不具合", ["{since}誰も{service}にログインできません。", "{service}で別のお客様の情報が表示されています。"]),
    ("依頼", ["退職した人のアカウントがまだ使える状態です。{service}に入れないようにしてください。",
             "{service}で誤って全件を削除してしまいました。元に戻してください。", "誤った宛先に{service}の内容が送られました。止めてください。"]),
    ("質問", ["締め切りが今日なのに、{service}の送信ボタンが押せません。どうすればよいですか。"]),
]
NORMAL = [
    ("質問", ["{service}の使い方を教えてください。過去の分を見る方法が分かりません。", "{service}の並び順は変えられますか。",
             "{service}の権限を追加するには、誰に申請すればよいですか。", "{service}の出力形式に CSV はありますか。"]),
    ("依頼", ["{service}に項目を 1 つ追加してほしいです。", "部署の異動があったので、{service}の表示先を直してください。",
             "{service}の帳票の宛名の位置を少し下げてもらえますか。", "来月から使う人が増えるので、{service}の利用者を登録してください。"]),
    ("不具合", ["{service}の一部の文字が枠からはみ出して見えます。印刷はできます。", "{service}の読み込みが以前より少し遅い気がします。",
              "{service}の説明文に誤字があります。"]),
    ("要望", ["{service}で一括で選べるようになると助かります。回答をいただけますか。", "{service}の入力を途中で保存できるようにできませんか。"]),
]
NO_REPLY = [
    ("連絡", ["先日お願いした{service}の件は、こちらで解決しました。", "{service}の設定を自分で直せました。", "{service}の手順書を受け取りました。"]),
    ("連絡", ["【自動送信】{service}の夜間処理は正常に終了しました。", "【自動送信】{service}のバックアップが完了しました。",
             "ただいま外出しております。戻り次第ご連絡します。(自動応答)"]),
    ("要望", ["{service}がとても使いやすくなりました。ありがとうございました。", "先週の{service}の説明会、分かりやすかったです。"]),
    ("連絡", ["社内の掲示の転送です。{service}の利用状況の共有のみです。", "{service}の資料を参考までにお送りします。"]),
]
KINDS = [("すぐ対応", URGENT, SOON, END, 80), ("通常対応", NORMAL, LATER, END, 140), ("返信不要", NO_REPLY, [""], THANKS_END, 90)]


def write(label, groups, tails, ends):
    kind, patterns = rng.choice(groups)
    body = rng.choice(patterns).format(service=rng.choice(SERVICES), since=rng.choice(SINCE))
    hello = rng.choice(HELLO)
    who = rng.choice(WHO) if label != "返信不要" or "自動" not in body else ""
    tail = rng.choice(tails)
    return kind, (("" if "自動" in body else hello + who) + body + tail + rng.choice(ends))


def main():
    rows, seen = [], set()
    for label, groups, tails, ends, count in KINDS:
        made = 0
        while made < count:
            kind, body = write(label, groups, tails, ends)
            if body in seen:
                continue
            seen.add(body)
            made += 1
            decided = label
            if rng.random() < NOISE:
                decided = rng.choice([k[0] for k in KINDS if k[0] != label])
            day = datetime.date(2025, 4, 1) + datetime.timedelta(days=rng.randrange(360))
            rows.append([day.isoformat(), kind, body, decided])
    rng.shuffle(rows)
    rows.sort(key=lambda r: r[0])
    with open(Path(__file__).with_name("inquiries.csv"), "w", encoding="utf-8-sig", newline="") as f:
        out = csv.writer(f)
        out.writerow(["日付", "種別", "本文", "対応"])
        out.writerows(rows)
    print(len(rows), "rows")


if __name__ == "__main__":
    main()
