#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RagSystem.Search
{
    /// <summary>
    /// 聊天式关键词提取器
    /// 
    /// 从自然语言聊天输入中提取关键词，去除常见口语填充词和疑问句式。
    /// 支持：
    ///   - 中英文混合
    ///   - 去除疑问词/语气词/代词/量词等停用词
    ///   - 识别引号内的强调内容
    ///   - 识别"XXX的YYY"结构的复合关键词
    /// 
    /// 示例：
    ///   "这个xxx" → [xxx]
    ///   "你知道xxx吗？" → [xxx]
    ///   "他xzx就是个xxx" → [xzx, xxx]
    ///   "帮我查一下关于RAG的资料" → [RAG]
    ///   "请问什么是向量数据库" → [向量数据库]
    /// </summary>
    public static class KeywordExtractor
    {
        // 中文停用词表（口语常用填充词、疑问代词、语气词等）
        private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            // 疑问/语气词
            "什么","怎么","怎样","如何","为什么","为何","吗","呢","吧","啊","呀","哦","哎","嗯","哈","嘛","咯","喔",
            "请问","请","问","麻烦","帮","帮我","帮忙","能不能","可以","可以吗","可不可以",
            "知道","知道吗","懂","懂了","了解","理解","明白",
            "是不是","是不是的","对不对","好不好","行不行",
            // 代词
            "我","你","他","她","它","我们","你们","他们","她们","它们","咱们","大家","谁","哪","哪个","哪些","哪里","哪儿","某","某个","某些","此","彼","其","其他","其它","另外","另一个",
            // 指示词
            "这","这个","那个","这些","那些","这样","那样","这里","那里","这儿","那儿","这么","那么","怎","怎的","这麽","那样的","这样的",
            // 连词/介词
            "的","了","是","有","在","和","与","或","及","以","于","对","关于","有关","说到","说到这","说到那个","以及","并且","而且","但是","但","不过","然而","因为","所以","因此","由于","虽然","尽管","即使","如果","假如","只要","只有","除非","除了","除非","把","被","让","使","给","跟","向","从","到","往","为","为了","为着","按","按照","根据","据","凭","靠","仗","仰","本","本着","随着","沿","沿着","顺","顺着","当","当当","每当","趁","趁着","随着","顺着","任","任凭","依据","经过","通过","经由","由于","因为",
            // 量词/数词
            "个","些","点","点","下","会","能","可以","可","能","一","二","三","四","五","六","七","八","九","十","百","千","万","亿","零","两","几","多少","若干","许多","很多","不少","一些","一点","一下","一下子","一会","一会儿","一下","有点","有些",
            // 助动词/副词
            "就","才","还","也","都","已经","曾经","正在","将要","即将","刚","刚刚","正","恰","恰好","正好","恰巧","刚巧","正巧","刚","刚刚才","一直","总是","经常","常常","时常","偶尔","有时","从来","从不","从不曾","未曾","未曾","未曾","未曾","曾经","曾经","曾经","曾经","曾经","曾经","曾经","曾经","曾经","曾经","曾经",
            // 肯定/否定
            "是","不","没","没有","无","非","未","莫","勿","休","别","甭","不是","不会","不能","不行","不可以","没","没有","没什么","不算","不当","不尽","不满","不足","不过","不去","不做","不想","不要","不该","不应","不肯","不敢","不能","不会","不都","不全","不都","不甚","不很","不太","不很","不大","不怎么","不怎么样","不怎么样","不怎么","不太","不甚","不很","不大","不怎么","不怎么样",
            // 口语常用
            "就是","是个","是","的","了","吧","啊","呢","呀","哦","哎","嗯","哈","嘛","咯","喔","诶","咦","嘻","嘿","呵呵","哈哈","嘿嘿","嘻嘻","呵呵","哈哈","嘿嘿","嘻嘻",
            // 常见动词（口语中无实义）
            "说","说","讲","告诉","告诉","叫","叫","让","让","使","使","给","给","拿","拿","用","用","做","做","干","干","搞","搞","弄","弄","整","整","摆","摆","放","放","打","打","来","来","去","去","到","到","上","上","下","下","出","出","回","回","起","起","进","进","过","过","开","开","关","关","停","停","动","动","变","变","成","成","长","长","生","生","发","发","分","分","合","合","见","见","看","看","见","见","听","听","闻","闻","想","想","觉","觉","感","感","知","知","识","识","认","认","记","记","忘","忘","忆","忆","念","念","思","思","考","考","虑","虑","疑","疑","猜","猜","测","测","估","估","算","算","计","计","数","数","量","量","称","称","测","测","试","试","查","查","找","找","寻","寻","搜","搜","探","探","索","索","探","探","索","索","查","查","找","找","寻","寻","搜","搜","探","探","索","索","探","探","索","索",
            // 常见短语
            "一下","一下","一会儿","一会","一下子","一下","有点","有些","一些","一点","几个","几","若干","许多","很多","不少","一些","一点","一下","一会儿","一会","一下子","一下","有点","有些","一些","一点","几个","几","若干","许多","很多","不少",
        };

        // 英文停用词
        private static readonly HashSet<string> EnglishStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "the","a","an","is","are","was","were","be","been","being","have","has","had","do","does","did","will","would","could","should","may","might","must","can","shall","to","of","in","on","at","by","for","with","from","as","into","onto","upon","about","than","then","so","if","but","or","and","not","no","yes","this","that","these","those","there","here","where","when","why","how","what","who","whom","which","whose","it","its","i","you","he","she","we","they","them","us","my","your","his","her","our","their","me","him","hers","ours","theirs","myself","yourself","himself","herself","itself","ourselves","yourselves","themselves","what","whatever","whoever","whomever","whichever","whenever","wherever","however","whenever","wherever","however","whenever","wherever","however","whoever","whatever","whomever","whichever","whoever","whatever","whomever","whichever","whoever","whatever","whomever","whichever","whoever","whatever","whomever","whichever","whoever","whatever","whomever","whichever","whoever","whatever","whomever","whichever","whoever","whatever","whomever","whichever","whoever","whatever","whomever","whichever",
            "tell","know","think","want","need","like","get","got","make","made","go","went","come","came","take","took","give","gave","find","found","look","see","saw","heard","ask","asked","say","said","put","let","help","helped","use","used","try","tried","call","called","show","showed","keep","kept","seem","seemed","feel","felt","become","became","leave","left","please","maybe","perhaps","just","only","also","very","quite","too","still","even","ever","never","always","sometimes","often","usually","now","then","today","tomorrow","yesterday","soon","later","earlier","already","yet","again","once","twice","here","there","everywhere","nowhere","somewhere","anywhere","else","instead","rather","whether","either","neither","both","each","all","none","some","any","few","many","much","little","less","more","most","several","various","such","same","different","similar","another","other","particular","specific","general","certain","sure","kind","sort","type","way","method","reason","cause","result","effect","fact","case","point","matter","thing","things","someone","somebody","something","anyone","anybody","anything","everyone","everybody","everything","no","nothing","nobody","none","nowhere","anywhere","somewhere","everywhere","elsewhere",
        };

        // 引号匹配正则（捕获引号内的强调内容）
        private static readonly Regex QuotePattern = new Regex(
            @"[""''「『（(](.+?)[""''」』）)]",
            RegexOptions.Compiled | RegexOptions.Singleline);

        // 英文单词正则
        private static readonly Regex EnglishWordPattern = new Regex(
            @"[a-zA-Z][a-zA-Z0-9_\-]{1,}",
            RegexOptions.Compiled);

        // 中文连续字符正则
        private static readonly Regex ChinesePattern = new Regex(
            @"[\u4e00-\u9fff\u3400-\u4dbf\uf900-\ufaff]+",
            RegexOptions.Compiled);

        // 中文分隔符（在这些字符处切分）
        private static readonly char[] ChineseDelimiters = new[]
        {
            '，', '。', '！', '？', '；', '：', '、', '　',
            ',', '.', '!', '?', ';', ':',
            ' ', '\t', '\n', '\r',
            '"', '"', '\'', '\'',
            '「', '」', '『', '』',
            '（', '）', '(', ')',
            '【', '】', '《', '》',
            '…', '—', '·', '～'
        };

        /// <summary>
        /// 从聊天式输入中提取关键词
        /// </summary>
        /// <param name="input">用户的聊天输入</param>
        /// <param name="maxKeywords">最大关键词数量</param>
        /// <returns>提取的关键词列表（去重保序）</returns>
        public static List<string> Extract(string input, int maxKeywords = 10)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(input))
                return result;

            string text = input.Trim();

            // Step 1: 先提取引号内的内容（用户强调的内容）
            var quotedContents = new List<string>();
            var textWithoutQuotes = text;
            foreach (Match m in QuotePattern.Matches(text))
            {
                string content = m.Groups[1].Value.Trim();
                if (!string.IsNullOrWhiteSpace(content) && content.Length >= 2)
                {
                    quotedContents.Add(content);
                }
            }

            // Step 2: 按分隔符切分
            var segments = text.Split(ChineseDelimiters, StringSplitOptions.RemoveEmptyEntries);

            // Step 3: 提取每个段中的关键词
            foreach (var segment in segments)
            {
                string seg = segment.Trim();
                if (string.IsNullOrWhiteSpace(seg)) continue;

                // 英文单词直接提取（保留原文大小写）
                var englishMatches = EnglishWordPattern.Matches(seg);
                foreach (Match em in englishMatches)
                {
                    string word = em.Value;
                    if (!IsStopWord(word) && word.Length >= 2)
                    {
                        AddKeyword(result, word);
                    }
                }

                // 中文部分：提取连续中文片段后，去除首尾停用词，取核心
                foreach (Match cm in ChinesePattern.Matches(seg))
                {
                    string chinese = cm.Value;
                    var keywords = ExtractChineseKeywords(chinese);
                    foreach (var kw in keywords)
                    {
                        AddKeyword(result, kw);
                    }
                }

                // 混合词（中英文交替，如 "RAG数据库"）
                // 用英文单词分割后，剩余中文部分
                string remainingChinese = EnglishWordPattern.Replace(seg, " ");
                foreach (Match cm in ChinesePattern.Matches(remainingChinese))
                {
                    string chinese = cm.Value;
                    var keywords = ExtractChineseKeywords(chinese);
                    foreach (var kw in keywords)
                    {
                        AddKeyword(result, kw);
                    }
                }
            }

            // Step 4: 把引号内容作为高权重关键词加到最前
            foreach (var qc in quotedContents)
            {
                // 引号内容整体作为一个关键词
                AddKeywordToFront(result, qc);

                // 同时提取引号内容内部的子关键词
                var subKeywords = Extract(qc, maxKeywords);
                foreach (var sk in subKeywords)
                {
                    AddKeyword(result, sk);
                }
            }

            // Step 5: 如果没有提取到关键词，回退到原始文本（去掉首尾停用词）
            if (result.Count == 0)
            {
                string fallback = TrimStopWords(text);
                if (!string.IsNullOrWhiteSpace(fallback))
                {
                    result.Add(fallback);
                }
            }

            // Step 6: 限制数量
            if (result.Count > maxKeywords)
            {
                result = result.Take(maxKeywords).ToList();
            }

            return result;
        }

        /// <summary>
        /// 从中文片段中提取关键词
        /// 策略：去除首尾停用词，中间的"的/是/有"等做分隔
        /// </summary>
        private static List<string> ExtractChineseKeywords(string chinese)
        {
            var keywords = new List<string>();
            if (string.IsNullOrWhiteSpace(chinese))
                return keywords;

            // 按"的/是/有/和/与"等分隔成子短语
            var subPhrases = Regex.Split(chinese, @"[的是有和与及以及或者]", 
                RegexOptions.None)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            foreach (var phrase in subPhrases)
            {
                string trimmed = TrimStopWords(phrase);

                // 如果去除停用词后为空，但原文长度>=2，保留原文
                if (string.IsNullOrWhiteSpace(trimmed) && phrase.Length >= 2)
                {
                    // 检查是否全部是停用词
                    if (!IsAllStopWords(phrase))
                    {
                        AddKeyword(keywords, phrase);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(trimmed))
                {
                    // 长关键词（>=4字）尝试切分为 bigram
                    if (trimmed.Length >= 4)
                    {
                        // 保留完整关键词
                        AddKeyword(keywords, trimmed);

                        // 同时生成 bigram 用于 FTS 检索
                        // bigram 由 FTS.Tokenize 处理，这里不重复
                    }
                    else
                    {
                        AddKeyword(keywords, trimmed);
                    }
                }
            }

            return keywords;
        }

        /// <summary>
        /// 去除字符串首尾的停用词
        /// </summary>
        private static string TrimStopWords(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "";

            string result = text.Trim();

            // 从头部去除停用词（最多去除前3个）
            int maxHeadRemove = 3;
            int removed = 0;
            while (removed < maxHeadRemove && result.Length > 1)
            {
                bool found = false;
                // 按长度从长到短尝试匹配停用词
                for (int len = Math.Min(4, result.Length); len >= 1; len--)
                {
                    string prefix = result.Substring(0, len);
                    if (IsStopWord(prefix))
                    {
                        result = result.Substring(len).TrimStart();
                        removed++;
                        found = true;
                        break;
                    }
                }
                if (!found) break;
            }

            // 从尾部去除停用词
            removed = 0;
            while (removed < maxHeadRemove && result.Length > 1)
            {
                bool found = false;
                for (int len = Math.Min(4, result.Length); len >= 1; len--)
                {
                    string suffix = result.Substring(result.Length - len, len);
                    if (IsStopWord(suffix))
                    {
                        result = result.Substring(0, result.Length - len).TrimEnd();
                        removed++;
                        found = true;
                        break;
                    }
                }
                if (!found) break;
            }

            return result.Trim();
        }

        /// <summary>
        /// 判断是否为停用词
        /// </summary>
        private static bool IsStopWord(string word)
        {
            if (string.IsNullOrWhiteSpace(word))
                return false;

            // 单字符停用词只对中文有效
            if (word.Length == 1)
            {
                return StopWords.Contains(word);
            }

            return StopWords.Contains(word) || EnglishStopWords.Contains(word);
        }

        /// <summary>
        /// 判断字符串是否全部由停用词组成
        /// </summary>
        private static bool IsAllStopWords(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return true;

            // 逐字符检查
            for (int i = 0; i < text.Length; i++)
            {
                if (!IsStopWord(text[i].ToString()))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// 添加关键词（去重保序）
        /// </summary>
        private static void AddKeyword(List<string> list, string keyword)
        {
            keyword = keyword.Trim();
            if (string.IsNullOrWhiteSpace(keyword))
                return;
            if (keyword.Length < 2)
                return;

            // 完全匹配去重
            if (!list.Contains(keyword, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(keyword);
            }
        }

        /// <summary>
        /// 将关键词加到列表最前（引号内容高权重）
        /// </summary>
        private static void AddKeywordToFront(List<string> list, string keyword)
        {
            keyword = keyword.Trim();
            if (string.IsNullOrWhiteSpace(keyword))
                return;
            if (keyword.Length < 2)
                return;

            // 如果已存在，先移除再插到最前
            int existing = list.FindIndex(k => 
                k.Equals(keyword, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                list.RemoveAt(existing);
            }
            list.Insert(0, keyword);
        }
    }
}
