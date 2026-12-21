using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Invoices;

public static class Invoice
{
    public static readonly Dictionary<string, string> Labels = new()
    {
        ["invoice_no"] = "发票号码", ["date"] = "开票日期", ["seller"] = "销售方", ["buyer"] = "购买方",
        ["amount_excl"] = "金额", ["tax"] = "税额", ["amount"] = "价税合计", ["amount_cn"] = "金额大写",
        ["type"] = "票种", ["seller_tax_id"] = "销售方税号", ["buyer_tax_id"] = "购买方税号"
    };
    public static readonly string[] Required = ["invoice_no", "date", "amount"];
    public static Dictionary<string, string> Empty() => Labels.Keys.ToDictionary(k => k, _ => "");

    public static (Dictionary<string, string> Fields, string Text) Read(string path)
    {
        using var doc = PdfDocument.Open(path);
        StringBuilder full = new(), left = new(), right = new();
        foreach (var page in doc.GetPages())
        {
            List<Letter> row = [];
            void Flush()
            {
                var sorted = row.OrderBy(l => l.StartBaseLine.X).ToList();
                full.AppendLine(Line(sorted));
                left.AppendLine(Line(sorted.Where(l => l.StartBaseLine.X < page.Width / 2)));
                right.AppendLine(Line(sorted.Where(l => l.StartBaseLine.X >= page.Width / 2)));
                row.Clear();
            }
            foreach (var letter in page.Letters.OrderByDescending(l => l.StartBaseLine.Y))
            {
                if (row.Count > 0 && row[0].StartBaseLine.Y - letter.StartBaseLine.Y > 3) Flush();
                row.Add(letter);
            }
            Flush();
        }
        var text = full.ToString().Trim();
        if (text.Length == 0) throw new InvalidDataException("没有可提取的文字，暂不支持扫描件");
        return (Parse(text, left.ToString(), right.ToString()), text);
    }

    static string Line(IEnumerable<Letter> letters)
    {
        StringBuilder text = new();
        double end = double.MaxValue;
        foreach (var l in letters)
        {
            if (l.StartBaseLine.X - end > 3) text.Append(' ');
            text.Append(l.Value);
            end = l.EndBaseLine.X;
        }
        return text.ToString().Trim();
    }

    static string Capture(string text, string pattern) => Regex.Match(text, pattern).Groups[1].Value;

    public static string Date(string text)
    {
        var m = Regex.Match(text, @"(\d{4})[年./-](\d{1,2})[月./-](\d{1,2})");
        return m.Success ? $"{m.Groups[1]}年{m.Groups[2].Value.PadLeft(2, '0')}月{m.Groups[3].Value.PadLeft(2, '0')}日" : "";
    }

    static string TypeOf(string s)
    {
        bool special = s.Contains("专用");
        if (s.Contains("铁路电子客票")) return "铁路电子客票";
        if (s.Contains("通行费") && (s.Contains("电子发票") || s.Contains("数电票"))) return "通行费电子发票（普通）";
        if (s.Contains("数电票") || s.Contains("全面数字化电子发票")) return special ? "数电票（专用）" : "数电票（普通）";
        if (s.Contains("电子发票")) return special ? "电子专用发票" : "电子普通发票";
        return Capture(s, "((?:增值税)?(?:专用|普通)发票)");
    }

    static string Clean(string s)
    {
        // Only break up runs of three inside watermarked lines. Invoice numbers often contain real runs of zeroes.
        var lines = s.Replace("\r", "").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (Regex.IsMatch(line, @"([\u4e00-\u9fff])\1\1([\u4e00-\u9fff ])\2\2"))
                line = Regex.Replace(line, @"(.)\1\1", "$1");
            lines[i] = Regex.Replace(line, @"([一-龥].{1,60}?)\1\1", "$1", RegexOptions.None, TimeSpan.FromSeconds(1));
        }
        return string.Join('\n', lines);
    }

    public static Dictionary<string, string> Parse(string text, string left = "", string right = "")
    {
        text = Clean(text);
        var compact = Regex.Replace(text, @"[ \t]", "");
        var f = Empty();
        f["type"] = TypeOf(compact[..Math.Min(compact.Length, 800)]);
        f["invoice_no"] = Capture(compact, @"发票号码[:：]?\s*(\d{8,25})(?!\d)");
        if (f["invoice_no"] == "") f["invoice_no"] = Capture(compact, @"(?<!\d)(\d{20})(?!\d)");
        f["date"] = Date(Capture(compact, @"开票日期[:：]?\s*([^\n]+)"));
        if (f["date"] == "") f["date"] = Date(compact);
        f["amount_cn"] = Capture(compact, @"价税合计[（(]大写[）)]\s*([一-龥]+)");
        var total = Capture(compact, @"价税合计([^\n]*(?:\n(?!备注)[^\n]*)?)");
        f["amount"] = Capture(total, @"小写[)）]?\s*[¥￥´]?\s*(-?[\d,]+(?:\.\d{1,2})?)").Replace(",", "");
        if (f["amount"] == "") f["amount"] = Capture(total, @"(-?[\d,]+\.\d{1,2})").Replace(",", "");
        foreach (var line in text.Split('\n'))
        {
            if (!Regex.IsMatch(line, @"合\s*计") || line.Replace(" ", "").Contains("价税合计")) continue;
            var vals = Regex.Matches(line.Replace(",", ""), @"-?\d+\.\d{1,2}");
            if (vals.Count < 2) continue;
            f["amount_excl"] = vals[^2].Value;
            f["tax"] = vals[^1].Value;
            if (f["amount"] == "") f["amount"] = (Money(f["amount_excl"]) + Money(f["tax"])).ToString("F2", CultureInfo.InvariantCulture);
            break;
        }
        if (f["amount"] == "") f["amount"] = Regex.Matches(compact, @"[¥￥´](-?[\d,]+\.\d{1,2})").LastOrDefault()?.Groups[1].Value.Replace(",", "") ?? "";

        left = Clean(left);
        right = Clean(right);
        bool columns = Regex.IsMatch(right, @"名\s*称\s*[:：]") && !right.Contains("购买方名称") && left.Contains('名');
        void Party(string key, string label, string column)
        {
            var block = columns ? column : Capture(compact, label + @"((?:(?!购买方|销售方|项目名称|价税合计)[\s\S]){0,480})");
            var name = Capture(block, @"名\s*称\s*[:：]\s*([^\s:：]{2,80})");
            if (name == "") name = Capture(block, @"([一-龥A-Za-z0-9·（）()]{4,60}(?:公司|厂|店|事务所|中心|集团|医院|学校))");
            f[key] = Regex.Replace(name, @"^[购销买售]+|(?:统一社会信用代码|纳税人识别号).*$", "");
            f[key + "_tax_id"] = Capture(Regex.Replace(block, @"\s", ""), @"(?:纳税人识别号|统一社会信用代码)[^\dA-Z]*([0-9A-Z]{15,20})");
        }
        Party("buyer", "购买方", left);
        Party("seller", "销售方", right);
        return f;
    }

    public static decimal Money(string s) => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : 0;
}
