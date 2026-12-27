/* Strings of "What is this?" (explain.js). In the examples, a line is a row and "|" separates its cells. */
Object.assign(I18N.en, {
  'explain.button': 'What is this?',

  'explain.home.title': 'An AI reads everything for you and answers your questions, item by item',
  'explain.home.notes': 'Good for customer comments, inquiries, applications, contracts: things you would otherwise read one by one.\nIf the same kind of thing keeps coming in, you can turn it into a flow that runs every time.',

  'explain.ask.title': 'Ask every row the same questions, all at once',
  'explain.ask.s1': 'Put in what you have',
  'explain.ask.s2': 'Write what you want to know',
  'explain.ask.s3': 'Every row gets an answer',
  'explain.ask.head': 'Comment|Complaint?|Return?',
  'explain.ask.q1': 'Is this a complaint?',
  'explain.ask.q2': 'Will they come back?',
  'explain.ask.unsure': 'Unsure',
  'explain.ask.rows': 'Waited 15 minutes to pay|Yes|Unsure\nThe staff were so kind|No|Yes\nI will not come again|Yes|No',
  'explain.ask.notes': 'Where the AI was unsure, it says so, and you can check those first.\nWith documents such as contracts, you get a table of documents by points to check. ○ is yes, × is no, ？ means the AI was unsure, － means no answer.\nBefore the check starts, you see which columns go to the AI and can leave some out.',

  'explain.learn.title': 'Hand your usual sorting over to the AI, as far as it proves itself',
  'explain.learn.s1': 'Give it a list people have judged',
  'explain.learn.s2': 'The AI writes down how they decided',
  'explain.learn.s3': 'Check it on other rows, then choose how much to leave to it',
  'explain.learn.head': 'Inquiry|Decision',
  'explain.learn.rows': 'The send button does nothing. Due today|Urgent\nHow do I see past records?|Normal\nThe guide arrived. Thank you|No reply',
  'explain.learn.rules': 'Urgent|Work has stopped\nNormal|A question or a request\nNo reply|Thanks or a notice only',
  'explain.learn.checkHead': 'AI|People|',
  'explain.learn.check': 'Urgent|Urgent|=\nNormal|Normal|=\nNo reply|Normal|!',
  'explain.learn.same': 'Same',
  'explain.learn.differs': 'Different',
  'explain.learn.leave': 'Leave to the AI',
  'explain.learn.look': 'You look',
  'explain.learn.notes': 'You need an Excel or CSV file with a column that holds the decision, such as approved / rejected or who handled it.\nIn the end you get a flow that sorts new lists the same way. What the AI is unsure about comes to you.',

  'explain.guard.title': 'Stop an AI just before it does something risky on your PC',
  'explain.guard.s1': 'Claude Code is about to do something',
  'explain.guard.s2': 'It is checked before it runs',
  'explain.guard.s3': 'Risky things stop or ask you',
  'explain.guard.rows': 'git status|Left as is|Only reads\ngit push --force|Ask you|Rewrites what others see\ngit push --force origin main|Stop|Everyone’s main branch',
  'explain.guard.checks': 'Does it delete or overwrite?\nDoes it send something out?\nDoes it touch passwords or keys?',
  'explain.guard.notes': 'Nothing changes until you choose a folder below and register it. You can take it off at any time.\nOnly Claude Code is checked, and it cannot catch everything.'
});

Object.assign(I18N.ja, {
  'explain.button': 'これは何?',

  'explain.home.title': 'AI が全部読んで、あなたの質問に 1 件ずつ答えるアプリです',
  'explain.home.notes': 'お客様の声、問い合わせ、申請、契約書など、1 件ずつ読むのが大変なものに向いています。\n同じものが毎回届くなら、自動の流れにして繰り返し使えます。',

  'explain.ask.title': '全部の行に、同じ質問をまとめてする画面です',
  'explain.ask.s1': 'たまったものを置く',
  'explain.ask.s2': '知りたいことを書く',
  'explain.ask.s3': 'AI が全部の行に答える',
  'explain.ask.head': 'お客様の声|不満?|また来る?',
  'explain.ask.q1': '不満を言っていますか?',
  'explain.ask.q2': 'また来てくれそうですか?',
  'explain.ask.unsure': '迷い',
  'explain.ask.rows': '会計で 15 分待った|はい|迷い\n店員さんが親切だった|いいえ|はい\nもう行きません|はい|いいえ',
  'explain.ask.notes': 'AI が迷ったものには印が付くので、そこから見直せます。\n契約書などの文書を置くと、「書類 × 確認したいこと」の表になります。○ は「はい」、× は「いいえ」、？ は AI が迷ったもの、－ は答えなしです。\nチェックを始める前に、AI に送る列を確かめて、外せます。',

  'explain.learn.title': 'いつもの仕分けを、確かめながら AI に任せる画面です',
  'explain.learn.s1': '人が判断した一覧を渡す',
  'explain.learn.s2': 'AI が判断の基準を書く',
  'explain.learn.s3': '別の行で答え合わせをして、任せる量を決める',
  'explain.learn.head': '問い合わせ|人の判断',
  'explain.learn.rows': '送信ボタンが押せない。締め切りは今日|すぐ対応\n過去の分を見る方法は?|通常対応\n手順書が届きました。お礼まで|返信不要',
  'explain.learn.rules': 'すぐ対応|仕事が止まっている\n通常対応|質問や依頼\n返信不要|お礼や連絡だけ',
  'explain.learn.checkHead': 'AI|人|',
  'explain.learn.check': 'すぐ対応|すぐ対応|=\n通常対応|通常対応|=\n返信不要|通常対応|!',
  'explain.learn.same': '一致',
  'explain.learn.differs': '食い違い',
  'explain.learn.leave': 'AI に任せる',
  'explain.learn.look': '自分で見る',
  'explain.learn.notes': '用意するものは、「承認 / 却下」や「担当」のように、人の判断が書かれた列のある Excel か CSV です。\n最後に、新しい一覧を同じ基準で仕分ける流れができます。AI が迷ったものは、あなたに回ってきます。',

  'explain.guard.title': 'AI があなたの PC で危ない操作をする直前に、止める画面です',
  'explain.guard.s1': 'Claude Code が操作しようとする',
  'explain.guard.s2': '実行する前に確かめる',
  'explain.guard.s3': '危ないものは、止めるか聞く',
  'explain.guard.rows': 'git status|そのまま|読むだけ\ngit push --force|あなたに聞く|送った履歴を書き換える\ngit push --force origin main|止める|全員が使う main を壊しうる',
  'explain.guard.checks': '消したり上書きしたりしないか\n外に送らないか\nパスワードや鍵に触れないか',
  'explain.guard.notes': '下でフォルダを選んで登録するまで、何も変わりません。いつでも外せます。\n確かめるのは Claude Code の操作だけです。すべての危険を防げるわけではありません。'
});
