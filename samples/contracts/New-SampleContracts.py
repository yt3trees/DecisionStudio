"""Writes the sample contracts: 30 made-up service agreements in inbox/, the checklist and the answer table.

Only the standard library is used. Two of the contracts are printed to PDF with Microsoft Edge when it is
installed; without it they are written as .docx like the others.
"""
import csv
import html
import os
import shutil
import subprocess
import tempfile
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
INBOX = HERE / "inbox"
REFERENCE = HERE / "reference"

CLIENT = "株式会社青葉商事"
CLIENT_ADDRESS = "東京都千代田区見本町一丁目2番3号"
CLIENT_SIGNER = "代表取締役 青葉 一郎"

# Short name (heading of the table, column of answers.csv) and the question. "Yes" is always the good answer for the client.
CHECKS = [
    ("支払条件", "支払期日がはっきり定められ、締め日の翌月末日以降の後払いになっていますか？"),
    ("契約期間", "契約の開始日と終了日が定められていますか？"),
    ("自動更新", "契約の更新の決まりが書かれていて、甲にとって無理のない内容ですか？ (自動では更新しない、または1年ごとの更新なら「はい」。3年などの長い更新や、更新の条項がない場合は「いいえ」)"),
    ("秘密保持", "甲と乙の両方が秘密保持の義務を負っていますか？"),
    ("再委託", "乙が再委託するには、甲の事前の書面による承諾が必要になっていますか？"),
    ("賠償の上限", "乙が甲に損害を与えたとき、甲は十分な賠償を受けられますか？ (上限の定めがない、または12か月分の委託料が上限なら「はい」。1か月分などの低い上限や、賠償の条項がない場合は「いいえ」)"),
    ("解約の予告", "乙が途中で解約するには、数か月前の予告が必要ですか？"),
    ("準拠法", "準拠法が日本法と定められていますか？"),
    ("管轄", "裁判の管轄が、東京地方裁判所など甲の所在地の裁判所になっていますか？"),
    ("反社条項", "反社会的勢力を排除し、違反した相手との契約をすぐに解除できる定めがありますか？"),
    ("成果物の権利", "成果物の著作権などの権利が甲に移る定めになっていますか？"),
    ("検収", "検収の期間が納品から10日以上あり、不合格のときの直し方が定められていますか？"),
]

# Contractor, address, the court of that city, the work, what is delivered, monthly fee.
CONTRACTS = [
    ("若葉システム株式会社", "大阪市北区架空町二丁目4番1号", "大阪地方裁判所", "社内情報システムの保守運用", "月次の作業報告書及び修正したプログラム", 450000),
    ("合同会社ひなた制作", "福岡市中央区仮町三丁目1番8号", "福岡地方裁判所", "自社ウェブサイトの更新", "更新したウェブページ及び画像データ", 180000),
    ("株式会社しろくまデザイン", "札幌市中央区例町五丁目6番2号", "札幌地方裁判所", "販促物のデザイン制作", "ポスター及びチラシの版下データ", 260000),
    ("こもれび翻訳株式会社", "京都市下京区試町一丁目9番4号", "京都地方裁判所", "製品資料の翻訳", "翻訳した文書のデータ", 140000),
    ("株式会社あさなぎ映像", "名古屋市中区架空通二丁目3番5号", "名古屋地方裁判所", "商品紹介動画の制作", "編集済みの動画データ", 380000),
    ("やまびこリサーチ合同会社", "仙台市青葉区仮町四丁目2番7号", "仙台地方裁判所", "市場動向の調査", "月次の調査報告書", 320000),
    ("株式会社つむぎ文書サービス", "広島市中区例町三丁目5番1号", "広島地方裁判所", "業務マニュアルの改訂", "改訂したマニュアルの原稿データ", 150000),
    ("合同会社まなびの舎", "神戸市中央区試町六丁目1番3号", "神戸地方裁判所", "社員研修の教材作成", "研修教材及び確認テスト", 220000),
    ("株式会社かざぐるまデータ", "新潟市中央区架空町一丁目7番2号", "新潟地方裁判所", "商品データの整備", "整備した商品データの一覧", 170000),
    ("みずたま事務代行株式会社", "静岡市葵区仮町二丁目8番6号", "静岡地方裁判所", "経理帳票の入力", "入力済みの帳票データ及び確認表", 130000),
    ("株式会社ほしぞら開発", "大阪市中央区例町四丁目4番4号", "大阪地方裁判所", "受注管理システムの改修", "改修したプログラム及び設計書", 620000),
    ("合同会社ことのは編集室", "福岡市博多区試町一丁目2番9号", "福岡地方裁判所", "社内報の編集", "社内報の版下データ", 160000),
    ("株式会社もみじ印刷企画", "金沢市架空町三丁目6番1号", "金沢地方裁判所", "会社案内の企画制作", "会社案内の原稿及び版下データ", 240000),
    ("なぎさクラウド株式会社", "高松市仮町五丁目3番2号", "高松地方裁判所", "クラウド環境の監視", "月次の監視報告書及び手順書", 410000),
    ("株式会社たんぽぽ写真工房", "熊本市中央区例町二丁目1番5号", "熊本地方裁判所", "商品写真の撮影", "撮影し加工した写真データ", 120000),
    ("合同会社りんどう分析", "長野市試町四丁目9番8号", "長野地方裁判所", "販売データの分析", "分析報告書及び集計表", 350000),
    ("株式会社くすのき設計室", "岡山市北区架空町六丁目2番3号", "岡山地方裁判所", "店舗レイアウトの設計", "設計図面及び仕様書", 290000),
    ("ゆうなぎ通訳サービス株式会社", "那覇市仮町一丁目4番7号", "那覇地方裁判所", "海外取引の通訳と議事録作成", "議事録及び要約資料", 210000),
    ("株式会社いなほ広告", "大阪市西区例町三丁目7番9号", "大阪地方裁判所", "広告素材の制作", "広告用の画像及び文案", 330000),
    ("合同会社すずらんサポート", "札幌市北区試町二丁目5番4号", "札幌地方裁判所", "問い合わせ対応の手順整備", "手順書及び回答例の一覧", 190000),
    ("株式会社はやぶさテック", "名古屋市東区架空町五丁目8番1号", "名古屋地方裁判所", "社内ネットワークの保守", "保守報告書及び構成図", 270000),
    ("こだま音響制作株式会社", "京都市中京区仮町四丁目3番6号", "京都地方裁判所", "案内放送の音声制作", "収録した音声データ", 110000),
    ("株式会社あけぼのコンサルティング", "仙台市宮城野区例町一丁目6番2号", "仙台地方裁判所", "業務改善の助言", "改善提案書及び議事録", 540000),
    ("合同会社かもめ物流企画", "神戸市兵庫区試町三丁目2番8号", "神戸地方裁判所", "配送計画の作成", "配送計画表及び実績の報告書", 230000),
    ("株式会社ききょう法人研修", "広島市南区架空町二丁目9番5号", "広島地方裁判所", "管理職向け研修の企画", "研修の企画書及び教材", 310000),
    ("しおさいソフト株式会社", "福岡市早良区仮町五丁目1番2号", "福岡地方裁判所", "勤怠管理ツールの開発", "開発したプログラム及び操作説明書", 580000),
    ("株式会社どんぐり工房", "静岡市駿河区例町四丁目7番3号", "静岡地方裁判所", "展示会用の装飾物の制作", "装飾物の設計図及び版下データ", 250000),
    ("合同会社うみねこ情報", "金沢市試町一丁目8番4号", "金沢地方裁判所", "業界情報の収集と要約", "週次の情報要約資料", 90000),
    ("株式会社さざんか会計支援", "新潟市西区架空町三丁目4番9号", "新潟地方裁判所", "経費精算の点検", "点検結果の一覧及び指摘事項の報告書", 200000),
    ("ひばりウェブ株式会社", "高松市仮町二丁目6番7号", "高松地方裁判所", "採用サイトの運営支援", "掲載する原稿及び画像データ", 175000),
]

# What is wrong in each contract: check name -> "missing" or "bad" (unfavourable to the client).
DEFECTS = [
    {},
    {"再委託": "bad"},
    {"賠償の上限": "bad", "検収": "bad"},
    {"反社条項": "missing"},
    {},
    {"支払条件": "bad", "自動更新": "bad", "管轄": "bad"},
    {"秘密保持": "bad"},
    {"成果物の権利": "bad", "解約の予告": "bad"},
    {},
    {"準拠法": "missing", "管轄": "missing"},
    {"賠償の上限": "bad"},
    {"契約期間": "bad", "検収": "missing"},
    {},
    {"解約の予告": "missing", "反社条項": "bad", "再委託": "missing"},
    {"自動更新": "bad"},
    {"支払条件": "missing", "成果物の権利": "missing"},
    {},
    {"秘密保持": "missing"},
    {"準拠法": "bad", "管轄": "bad", "賠償の上限": "missing"},
    {"検収": "bad"},
    {"再委託": "bad", "成果物の権利": "bad"},
    {},
    {"契約期間": "missing"},
    {"支払条件": "bad", "解約の予告": "bad"},
    {"自動更新": "missing", "反社条項": "missing", "検収": "bad"},
    {"成果物の権利": "bad"},
    {},
    {"秘密保持": "bad", "賠償の上限": "bad"},
    {"管轄": "bad"},
    {"支払条件": "missing", "再委託": "missing", "準拠法": "missing"},
]

AS_PDF = {7, 19}

FAMILY_NAMES = "佐野 中村 小林 加藤 吉田 山田 松本 井上 木村 清水 山崎 森 池田 橋本 石川 前田 藤井 岡本 長谷川 村上 近藤 坂本 遠藤 青木 西村 福田 太田 三浦 藤原 岡田".split()
GIVEN_NAMES = "健一 由美 直樹 恵子 和也 真理 拓也 裕子 達也 久美子".split()


def clauses(number, defects):
    """(title, paragraphs) of each article. A defect either leaves the article out or words it against the client."""
    contractor, _, court, work, delivered, fee = CONTRACTS[number - 1]
    other = number % 2  # Two wordings of the sound clauses, so the answer does not hang on one phrase.

    def pick(check, good, bad=None, missing=None):
        kind = defects.get(check)
        if kind is None:
            return good[other % len(good)]
        return bad if kind == "bad" else missing

    out = [("目的", [f"甲は、乙に対し、{work}に関する業務(以下「本業務」という。)を委託し、乙はこれを受託する。"]),
           ("本業務の内容", [f"本業務の内容は、{work}及びこれに付随する作業とする。乙は、毎月の成果として{delivered}(以下「成果物」という。)を甲に納入する。",
                       "作業の具体的な範囲、納入の期日及び方法は、甲乙が協議して書面で定める。"]),
           ("善管注意義務", ["乙は、善良な管理者の注意をもって本業務を行い、関係する法令を守るものとする。",
                       "乙は、本業務の進み具合について甲から報告を求められたときは、速やかに応じる。"])]

    money = f"本業務の委託料は、月額{fee:,}円(消費税及び地方消費税を除く。)とする。"
    pay = pick("支払条件",
               ["乙は毎月末日に当月分を締めて請求書を発行し、甲は翌月末日までに乙の指定する口座へ振り込んで支払う。振込手数料は甲の負担とする。",
                "甲は、毎月末日締めで乙が発行する請求書に基づき、締め日の翌月末日までに銀行振込により支払う。振込手数料は甲が負担する。"],
               bad="甲は、乙の請求書を受け取った日から7日以内に、銀行振込により支払う。期日を過ぎたときは、年14.6パーセントの遅延損害金を加算する。",
               missing="支払の時期及び方法は、甲乙が別途協議して定める。")
    out.append(("委託料及び支払", [money, pay]))

    year = 2026 + number % 2
    term = pick("契約期間",
                [f"本契約の有効期間は、{year}年4月1日から{year + 1}年3月31日までの1年間とする。",
                 f"本契約は、{year}年10月1日から効力を生じ、{year + 1}年9月30日に満了する。"],
                bad=f"本契約は、{year}年4月1日から効力を生じる。終了の時期は、本業務の状況をみて甲乙が別途協議して定める。")
    if term:
        out.append(("契約期間", [term]))

    if "契約期間" in defects:
        renewal = "本契約は、自動では更新しない。本業務を続ける場合は、甲乙が改めて書面で合意する。"
    else:
        renewal = pick("自動更新",
                       ["期間満了の3か月前までに、甲乙いずれからも書面による申出がないときは、本契約は同一の条件でさらに1年間更新されるものとし、以後も同様とする。",
                        "本契約は、期間の満了により終了し、自動では更新しない。更新する場合は、満了の1か月前までに甲乙が書面で合意する。"],
                       bad="期間満了の6か月前までに甲から書面による申出がないときは、本契約は同一の条件でさらに3年間更新されるものとし、以後も同様とする。")
    if renewal:
        out.append(("更新", [renewal]))

    acceptance = pick("検収",
                      ["甲は、成果物の納入を受けた日から10営業日以内に検査し、その結果を乙に書面で通知する。",
                       "甲は、納入の日から14日以内に成果物を検査し、合否を乙に通知する。"],
                      bad="甲は、成果物の納入を受けた日から3日以内に検査する。この期間内に甲から書面による異議がないときは、成果物は検査に合格したものとみなし、乙は修補の義務を負わない。")
    if acceptance:
        fix = [] if "検収" in defects else ["検査に合格しないときは、乙は、甲が指定する期限までに無償で修補し、改めて甲の検査を受ける。"]
        out.append(("検収", [acceptance, *fix]))

    rights = pick("成果物の権利",
                  ["成果物に関する著作権(著作権法第27条及び第28条の権利を含む。)その他の権利は、検査に合格した時に乙から甲へ移転する。乙は、甲に対して著作者人格権を行使しない。",
                   "成果物の所有権及び著作権(著作権法第27条及び第28条の権利を含む。)は、委託料の支払により乙から甲に移る。乙は著作者人格権を行使しないものとする。"],
                  bad="成果物に関する著作権その他の権利は、すべて乙に帰属する。甲は、甲の社内で利用する目的に限り、成果物を利用することができる。")
    if rights and "検収" in defects and defects.get("検収") == "missing":
        rights = rights.replace("検査に合格した時に", "納入の時に")
    if rights:
        out.append(("成果物の権利", [rights]))

    secret = pick("秘密保持",
                  ["甲及び乙は、本契約に関して知り得た相手方の技術上又は営業上の情報を秘密として扱い、相手方の書面による承諾なく第三者に開示し、又は本業務以外の目的に使ってはならない。",
                   "甲と乙は、それぞれ、本業務を通じて相手方から受け取った非公開の情報を厳重に管理し、相手方の事前の承諾がない限り第三者に漏らさない。"],
                  bad="甲は、本契約に関して乙から開示を受けた技術上又は営業上の情報を秘密として扱い、乙の書面による承諾なく第三者に開示してはならない。")
    if secret:
        out.append(("秘密保持", [secret] + ([] if "秘密保持" in defects else ["この条の義務は、本契約の終了後も3年間存続する。"])))

    resale = pick("再委託",
                  ["乙は、甲の事前の書面による承諾がなければ、本業務の全部又は一部を第三者に再委託してはならない。",
                   "乙が本業務の一部を第三者に再委託するときは、あらかじめ甲の書面による承諾を得なければならない。全部の再委託はできない。"],
                  bad="乙は、甲の承諾を得ることなく、本業務の全部又は一部を乙の選ぶ第三者に再委託することができる。")
    if resale:
        out.append(("再委託", [resale]))

    damage = pick("賠償の上限",
                  ["甲又は乙は、本契約に違反して相手方に損害を与えたときは、その損害を賠償する責任を負う。",
                   "乙は、本契約の違反により甲に損害を与えたときは、甲に対してその損害を賠償する。賠償額の上限は、損害の原因が生じた時から遡って12か月間の委託料の合計額とする。ただし、乙の故意又は重大な過失による場合は、上限を設けない。"],
                  bad="乙は、本契約の違反により甲に損害を与えたときは、損害を賠償する。ただし、賠償額は、原因のいかんを問わず、委託料の1か月分を上限とする。")
    if damage:
        out.append(("損害賠償", [damage]))

    cancel = pick("解約の予告",
                  ["甲又は乙は、相手方に対し3か月前までに書面で通知することにより、本契約を中途で解約することができる。",
                   "甲は1か月前まで、乙は3か月前までに、それぞれ相手方へ書面で通知することにより、本契約を解約することができる。"],
                  bad="乙は、2週間前までに甲に通知することにより、いつでも本契約を解約することができる。甲は、乙の同意がなければ本契約を中途で解約することができない。")
    if cancel:
        out.append(("中途解約", [cancel]))

    out.append(("契約の解除", ["甲又は乙は、相手方が本契約に違反し、相当の期間を定めて是正を求めても改めないときは、本契約の全部又は一部を解除することができる。"]))

    anti = pick("反社条項",
                ["甲及び乙は、自らが暴力団その他の反社会的勢力でないこと、及び反社会的勢力と関係を持たないことを表明し、将来にわたって保証する。\n相手方がこれに違反したときは、何らの催告をせず、直ちに本契約を解除することができる。解除した側は、相手方の損害を賠償しない。",
                 "甲と乙は、自社及びその役員が反社会的勢力に当たらないことを確約する。\n一方がこの確約に反した場合、他方は、催告なしに直ちに本契約を解除できるものとする。"],
                bad="甲及び乙は、自らが反社会的勢力でないことを表明する。")
    if anti:
        out.append(("反社会的勢力の排除", anti.split("\n")))

    law = pick("準拠法",
               ["本契約は、日本法に準拠し、日本法に従って解釈する。", "本契約の成立、効力及び解釈については、日本法を適用する。"],
               bad="本契約は、シンガポール共和国の法律に準拠し、同国の法律に従って解釈する。")
    if law:
        out.append(("準拠法", [law]))

    venue = pick("管轄",
                 ["本契約に関する紛争については、東京地方裁判所を第一審の専属的合意管轄裁判所とする。",
                  "本契約について訴えを提起するときは、東京地方裁判所を第一審の専属的な管轄裁判所とする。"],
                 bad=f"本契約に関する紛争については、乙の本店所在地を管轄する{court}を第一審の専属的合意管轄裁判所とする。")
    if venue:
        out.append(("管轄", [venue]))

    out.append(("協議", ["本契約に定めのない事項及び本契約の解釈に疑いが生じた事項は、甲乙が誠意をもって協議して解決する。"]))
    return out


def document(number):
    """Lines of the contract as (kind, text); kind is title, head or body."""
    contractor, address = CONTRACTS[number - 1][:2]
    lines = [("title", "業務委託契約書"),
             ("body", f"{CLIENT}(以下「甲」という。)と{contractor}(以下「乙」という。)は、次のとおり業務委託契約(以下「本契約」という。)を締結する。")]
    for i, (title, paragraphs) in enumerate(clauses(number, DEFECTS[number - 1]), 1):
        lines.append(("head", f"第{i}条({title})"))
        lines.extend(("body", p) for p in paragraphs)
    signer = f"{FAMILY_NAMES[number - 1]} {GIVEN_NAMES[number % len(GIVEN_NAMES)]}"
    role = "代表社員" if "合同会社" in contractor else "代表取締役"
    lines += [("body", "本契約の締結を証するため、本書2通を作成し、甲乙が記名押印の上、各1通を保有する。"),
              ("body", f"{2026 + number % 2}年3月{10 + number % 18}日"),
              ("body", f"甲  {CLIENT_ADDRESS}"), ("body", f"　　{CLIENT}  {CLIENT_SIGNER}"),
              ("body", f"乙  {address}"), ("body", f"　　{contractor}  {role} {signer}")]
    return lines


def write_docx(path, lines):
    def paragraph(kind, text):
        size = {"title": 32, "head": 21, "body": 21}[kind]
        align = '<w:jc w:val="center"/>' if kind == "title" else ""
        space = ' w:before="120"' if kind == "head" else ""
        weight = "<w:b/>" if kind != "body" else ""
        return (f'<w:p><w:pPr><w:spacing{space} w:after="60"/>{align}</w:pPr><w:r><w:rPr>{weight}<w:sz w:val="{size}"/></w:rPr>'
                f'<w:t xml:space="preserve">{html.escape(text)}</w:t></w:r></w:p>')

    head = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
    word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main"
    parts = {
        "[Content_Types].xml": '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
                               '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
                               '<Default Extension="xml" ContentType="application/xml"/>'
                               '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>',
        "_rels/.rels": '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
                       '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>',
        "word/document.xml": f'<w:document xmlns:w="{word}"><w:body>{"".join(paragraph(*l) for l in lines)}'
                             '<w:sectPr><w:pgSz w:w="11906" w:h="16838"/><w:pgMar w:top="1418" w:right="1304" w:bottom="1418" w:left="1304"/></w:sectPr></w:body></w:document>',
    }
    with zipfile.ZipFile(path, "w") as zf:
        for name, xml in parts.items():
            # A fixed time keeps the file the same when the script is run again.
            info = zipfile.ZipInfo(name, date_time=(2026, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            zf.writestr(info, head + xml)


def find_edge():
    for root in (os.environ.get("ProgramFiles(x86)"), os.environ.get("ProgramFiles")):
        if root:
            path = Path(root) / "Microsoft/Edge/Application/msedge.exe"
            if path.exists():
                return str(path)
    return shutil.which("msedge")


def write_pdf(edge, path, lines):
    body = "".join(f'<p class="{kind}">{html.escape(text)}</p>' for kind, text in lines)
    page = ('<!doctype html><meta charset="utf-8"><title>業務委託契約書</title><style>@page{size:A4;margin:22mm}'
            'body{font-family:"MS Mincho",serif;font-size:10.5pt;line-height:1.7}p{margin:0 0 3pt;white-space:pre-wrap}'
            '.title{text-align:center;font-size:16pt;font-weight:bold;margin-bottom:14pt}.head{font-weight:bold;margin-top:8pt}</style>' + body)
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as work:
        source = Path(work) / "contract.html"
        source.write_text(page, encoding="utf-8")
        subprocess.run([edge, "--headless=new", "--disable-gpu", f"--user-data-dir={Path(work) / 'profile'}",
                        "--no-pdf-header-footer", f"--print-to-pdf={path}", source.as_uri()],
                       check=True, capture_output=True, timeout=120)
    if not path.exists():
        raise RuntimeError(f"Edge did not write {path.name}")


def main():
    assert len(CONTRACTS) == len(DEFECTS) == 30
    INBOX.mkdir(exist_ok=True)
    REFERENCE.mkdir(exist_ok=True)
    for old in INBOX.glob("業務委託契約書-*"):
        old.unlink()

    edge = find_edge()
    rows = []
    for number, (contractor, *_) in enumerate(CONTRACTS, 1):
        short = contractor.replace("株式会社", "").replace("合同会社", "")
        lines = document(number)
        pdf = number in AS_PDF and edge is not None
        name = f"業務委託契約書-{number:02}-{short}.{'pdf' if pdf else 'docx'}"
        if pdf:
            write_pdf(edge, INBOX / name, lines)
        else:
            write_docx(INBOX / name, lines)
        defects = DEFECTS[number - 1]
        rows.append([name] + [{None: "○", "missing": "欠落", "bad": "不利"}[defects.get(check)] for check, _ in CHECKS])

    (HERE / "checklist.txt").write_text("".join(f"{name}: {q}\n" for name, q in CHECKS), encoding="utf-8", newline="\n")
    with open(REFERENCE / "answers.csv", "w", encoding="utf-8-sig", newline="") as f:
        writer = csv.writer(f)
        writer.writerow(["ファイル名"] + [check for check, _ in CHECKS])
        writer.writerows(rows)
    print(f"{len(rows)} contracts in {INBOX}" + ("" if edge else " (Edge not found: all written as .docx)"))


if __name__ == "__main__":
    main()
