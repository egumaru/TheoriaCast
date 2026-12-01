using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lucene.Net.Analysis.Ja;
using Lucene.Net.Analysis.Ja.TokenAttributes;
using Lucene.Net.Analysis.TokenAttributes;

namespace TheoriaCast.Music;

internal static class VocalLyrics
{
    internal sealed record Line(int line_index, string original, string reading, int? mora_count, int long_vowel_count,
        string[] unresolved_tokens, string? section);
    private const string Brackets = @"\[[^\]]*\]|【[^】]*】|［[^］]*］|\([^)]*\)|（[^）]*）|<[^>]*>|＜[^＞]*＞";
    private const string Direction = @"^(?:#|※|ト書き|演奏指示|間奏(?:$|[：:])|前奏(?:$|[：:])|後奏(?:$|[：:])|(?:短い|長い)?(?:ピアノ|ギター|ドラム|ストリングス)の(?:導入|間奏|ソロ)|(?:intro|outro|instrumental|verse|chorus|bridge)(?:\s*\d+)?$)";
    private static readonly Dictionary<string,string> WorkerWords = new()
        {["根菜"]="こんさい",["気に入る"]="きにいる",["入る"]="はいる",["開ける"]="あける",["ページ"]="ぺーじ"};
    private static readonly Regex Kanji=new(@"[\p{IsCJKUnifiedIdeographs}\p{IsCJKUnifiedIdeographsExtensionA}々]");
    private static string NormalizeReading(string text)=>string.Concat(text.Normalize(NormalizationForm.FormKC)
        .Select(c=>c is >= 'ァ' and <= 'ヶ'?(char)(c-96):c));
    private static string DictionaryReading(string text)
    {
        if(!Kanji.IsMatch(text))return text;
        using var tokenizer=new JapaneseTokenizer(new StringReader(text),null,false,JapaneseTokenizerMode.NORMAL);
        var offset=tokenizer.AddAttribute<IOffsetAttribute>();
        var reading=tokenizer.AddAttribute<IReadingAttribute>();
        var result=new StringBuilder();
        int end=0;
        tokenizer.Reset();
        while(tokenizer.IncrementToken()){
            string term=text[offset.StartOffset..offset.EndOffset];
            result.Append(text,end,offset.StartOffset-end);
            string? kana=Kanji.IsMatch(term)?reading.GetReading():null;
            result.Append(string.IsNullOrEmpty(kana)?term:kana);
            end=offset.EndOffset;
        }
        tokenizer.End();
        return result.Append(text,end,text.Length-end).ToString();
    }
    private static readonly Regex Header=new(@"^(?:\[|【|［|%)?\s*(intro|前奏|イントロ|verse|[aａ]メロ|pre[- ]?chorus|[bｂ]メロ|chorus|サビ|bridge|ブリッジ|interlude|間奏|outro|後奏|アウトロ)[ _-]*(\d*)\s*[\]】］]?$", RegexOptions.IgnoreCase);
    internal static string? Section(string text)
    {
        var m=Header.Match(text.Trim());
        if(!m.Success)return null;
        return m.Groups[1].Value.ToLowerInvariant() switch {
            "前奏" or "イントロ"=>"intro","aメロ" or "ａメロ"=>"verse","bメロ" or "ｂメロ" or "pre chorus" or "prechorus"=>"pre-chorus",
            "サビ"=>"chorus","ブリッジ"=>"bridge","間奏"=>"interlude","後奏" or "アウトロ"=>"outro",var name=>name};
    }
    private static string Year(string digits)
    {
        string[] kana=["","いち","に","さん","よん","ご","ろく","なな","はち","きゅう"];
        var normalized=string.Concat(digits.Select(c=>char.IsAsciiDigit(c)?c:(char)('0'+"〇一二三四五六七八九".IndexOf(c=='零'?'〇':c))));
        var result=new StringBuilder();
        for(int i=0;i<4;i++){
            int d=normalized[i]-'0'; if(d==0)continue;
            result.Append((i,d) switch{(0,3)=>"さんぜん",(0,8)=>"はっせん",(1,3)=>"さんびゃく",(1,6)=>"ろっぴゃく",(1,8)=>"はっぴゃく",
                _=>(d==1 && i<3?"":kana[d])+new[]{"せん","ひゃく","じゅう",""}[i]});
        }
        return result+"ねん";
    }
    private static string ReplaceOnce(string text, IReadOnlyDictionary<string,string> rules)
    {
        var keys=rules.Keys.Where(k=>k.Length>0 && text.Contains(k,StringComparison.Ordinal)).OrderByDescending(k=>k.Length).ToArray();
        var result=new StringBuilder();
        for(int i=0;i<text.Length;){
            var key=keys.FirstOrDefault(k=>text.AsSpan(i).StartsWith(k,StringComparison.Ordinal));
            if(key==null)result.Append(text[i++]);
            else {result.Append(rules[key]);i+=key.Length;}
        }
        return result.ToString();
    }
    internal static Line[] Read(JobSpec job)
    {
        var lines=new List<(string Text,string? Section)>();
        string? section=null;
        var occurrences=new Dictionary<string,int>();
        foreach(string raw in job.lyrics.Split('\n')){
            var normalized=raw.Normalize(NormalizationForm.FormKC);
            var name=Section(normalized);
            if(name!=null){occurrences[name]=occurrences.GetValueOrDefault(name)+1;
                section=name+"_"+occurrences[name];continue;}
            var cleaned=Regex.Replace(raw,Brackets,"").Trim();
            if(cleaned.Length>0 && !Regex.IsMatch(Regex.Replace(normalized,Brackets,"").Trim(),Direction,RegexOptions.IgnoreCase))lines.Add((cleaned,section));
        }
        var source=NormalizeReading(string.Join("\n",lines.Select(l=>l.Text)));
        var rules=WorkerWords.ToDictionary(kv=>NormalizeReading(kv.Key),kv=>kv.Value);
        if(Regex.IsMatch(job.theme+" "+source,"金融|株価|投資|取引|相場|為替"))rules["市場"]="しじょう";
        foreach(Match m in Regex.Matches(source,@"(?<![〇零一二三四五六七八九])([一二][〇零一二三四五六七八九]{3})(?=年)|(?<!\d)([12]\d{3})(?=年)"))
            rules[m.Value+"年"]=Year(m.Value);
        foreach(var (word,reading) in job.readings??[])rules[NormalizeReading(word)]=NormalizeReading(reading);
        return lines.Select((line,i)=>{
            string reading=NormalizeReading(DictionaryReading(ReplaceOnce(NormalizeReading(line.Text),rules)));
            int count=0,longVowels=0;
            var unknown=new List<string>();
            bool previousKana=false,combine=false;
            for(int n=0;n<reading.Length;n++){
                char c=reading[n];
                if("ゃゅょぁぃぅぇぉゎ".Contains(c)){if(!combine)count++;previousKana=true;combine=false;continue;}
                if(c=='ー' || (previousKana && c is '〜' or '~')){count++;longVowels++;previousKana=true;combine=false;continue;}
                if(c is >= 'ぁ' and <= 'ゖ'){
                    if(c!='っ' || (n+1<reading.Length && (char.IsLetterOrDigit(reading[n+1]) || reading[n+1]=='ー'))) count++;
                    previousKana=true;combine=!"んっゕゖあいえお".Contains(c);continue;
                }
                previousKana=combine=false;
                if("[]【】()<>".Contains(c) || (!char.IsWhiteSpace(c) && !"〜~、。・，,.!！?？:：;；…「」『』“”\"'—-♪♫♬".Contains(c))){
                    int start=n;
                    while(n+1<reading.Length && char.IsLetterOrDigit(reading[n+1]) && !(reading[n+1] is >= 'ぁ' and <= 'ゖ'))n++;
                    unknown.Add(reading[start..(n+1)]);
                }
            }
            return new Line(i,line.Text,reading,unknown.Count==0?count:null,longVowels,unknown.Distinct().ToArray(),line.Section);
        }).ToArray();
    }
}

