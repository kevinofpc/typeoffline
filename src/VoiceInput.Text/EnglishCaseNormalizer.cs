using System.Text;

namespace VoiceInput.Text;

/// <summary>
/// 高频办公与金融英文缩写词边界大小写规范化（v1.6.0 T1-2）。
/// 纯函数、无状态、无 I/O；严格校验独立词边界，绝不误改普通英文词子串、文件名后缀、邮箱、URL 或代码下划线变量。
/// </summary>
public static class EnglishCaseNormalizer
{
    /// <summary>无歧义高频办公/金融/技术术语规范大小写映射。</summary>
    private static readonly Dictionary<string, string> Unambiguous = new(StringComparer.OrdinalIgnoreCase)
    {
        // 办公与效率软件
        ["oa"] = "OA",
        ["wps"] = "WPS",
        ["pdf"] = "PDF",
        ["ppt"] = "PPT",
        ["pptx"] = "PPTX",
        ["docx"] = "DOCX",
        ["xlsx"] = "XLSX",
        ["excel"] = "Excel",
        ["outlook"] = "Outlook",
        ["rtx"] = "RTX",
        ["erp"] = "ERP",
        ["crm"] = "CRM",
        ["bpm"] = "BPM",
        ["bi"] = "BI",

        // 金融、银行与管理高频缩写
        ["lpr"] = "LPR",
        ["esg"] = "ESG",
        ["kpi"] = "KPI",
        ["okr"] = "OKR",
        ["gdp"] = "GDP",
        ["cpi"] = "CPI",
        ["ppi"] = "PPI",
        ["pmi"] = "PMI",
        ["roi"] = "ROI",
        ["roe"] = "ROE",
        ["roa"] = "ROA",
        ["npl"] = "NPL",
        ["aml"] = "AML",
        ["kyc"] = "KYC",
        ["cny"] = "CNY",
        ["rmb"] = "RMB",
        ["usd"] = "USD",
        ["hkd"] = "HKD",
        ["eur"] = "EUR",
        ["atm"] = "ATM",
        ["pos"] = "POS",
        ["cips"] = "CIPS",
        ["ipo"] = "IPO",
        ["etf"] = "ETF",
        ["reits"] = "REITs",
        ["sop"] = "SOP",
        ["sla"] = "SLA",
        ["ceo"] = "CEO",
        ["cfo"] = "CFO",
        ["cto"] = "CTO",
        ["cio"] = "CIO",
        ["hr"] = "HR",

        // IT / 信息科技常用缩写
        ["ai"] = "AI",
        ["llm"] = "LLM",
        ["api"] = "API",
        ["sdk"] = "SDK",
        ["sql"] = "SQL",
        ["vpn"] = "VPN",
        ["usb"] = "USB",
        ["wifi"] = "Wi-Fi",
        ["wi-fi"] = "Wi-Fi",
        ["cpu"] = "CPU",
        ["gpu"] = "GPU",
        ["ram"] = "RAM",
        ["ssd"] = "SSD",
        ["ip"] = "IP",
        ["id"] = "ID",
        ["ui"] = "UI",
        ["ux"] = "UX",
        ["url"] = "URL",
        ["qr"] = "QR",
        ["sms"] = "SMS",
        ["ocr"] = "OCR",
        ["asr"] = "ASR",
        ["tts"] = "TTS",
        ["rag"] = "RAG",
        ["html"] = "HTML",
        ["json"] = "JSON",
        ["xml"] = "XML",
        ["csv"] = "CSV",
    };

    /// <summary>在纯英文句子里是常见普通单词，仅在中英混排语境中按办公术语规范化的词条。</summary>
    private static readonly Dictionary<string, string> CjkContextOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        ["it"] = "IT",
        ["word"] = "Word",
    };

    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";

        bool hasCjk = false;
        foreach (char c in text)
        {
            if (CharUtil.IsCjk(c)) { hasCjk = true; break; }
        }

        var sb = new StringBuilder(text.Length + 4);
        int i = 0;
        while (i < text.Length)
        {
            if (!CharUtil.IsLatin(text[i]))
            {
                sb.Append(text[i]);
                i++;
                continue;
            }

            // 扫描连续拉丁字母段（特例支持 wi-fi 连字符）
            int start = i;
            while (i < text.Length && CharUtil.IsLatin(text[i])) i++;
            if (i + 2 <= text.Length && text[i] == '-' &&
                string.Equals(text[start..i], "wi", StringComparison.OrdinalIgnoreCase))
            {
                int k = i + 1;
                while (k < text.Length && CharUtil.IsLatin(text[k])) k++;
                if (string.Equals(text[(i + 1)..k], "fi", StringComparison.OrdinalIgnoreCase))
                    i = k;
            }

            string token = text[start..i];
            if (!IsCleanBoundary(text, start, i))
            {
                sb.Append(token);
                continue;
            }

            if (Unambiguous.TryGetValue(token, out var canonical))
            {
                sb.Append(canonical);
            }
            else if (hasCjk && CjkContextOnly.TryGetValue(token, out var cjkCanonical) && !IsFlankedByEnglishWords(text, start, i))
            {
                sb.Append(cjkCanonical);
            }
            else
            {
                sb.Append(token);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 独立词边界校验：前后不能紧贴字母、数字、下划线、点号、斜杠、反斜杠、@ 或冒号，
    /// 从而严格保护 report.pdf、wps.exe、hr@bank.com、https://api.example.com、my_ai_var、ip6 等不被误改。
    /// </summary>
    private static bool IsCleanBoundary(string s, int start, int end)
    {
        if (start > 0 && IsBlockedAdjacent(s[start - 1])) return false;
        if (end < s.Length && IsBlockedAdjacent(s[end])) return false;
        return true;
    }

    private static bool IsBlockedAdjacent(char c) =>
        CharUtil.IsLatinOrDigit(c) || c is '_' or '.' or '/' or '\\' or '@' or ':' or '-';

    /// <summary>判断词条两侧非空格字符是否包含英文字母（如 "do it now" / "one word"），避免在英文短语里误将 it/word 大写。</summary>
    private static bool IsFlankedByEnglishWords(string s, int start, int end)
    {
        int l = start - 1;
        while (l >= 0 && (s[l] == ' ' || s[l] == '\t')) l--;
        if (l >= 0 && CharUtil.IsLatin(s[l])) return true;

        int r = end;
        while (r < s.Length && (s[r] == ' ' || s[r] == '\t')) r++;
        if (r < s.Length && CharUtil.IsLatin(s[r])) return true;

        return false;
    }
}
