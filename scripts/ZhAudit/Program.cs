using System.Text;
using System.Text.RegularExpressions;
using ZhAudit;

Console.OutputEncoding = Encoding.UTF8;
var mode = args.FirstOrDefault();
if (args.Length > 1 || mode is not (null or "--self-test" or "--strict" or "--check" or "--help"))
{
    Console.Error.WriteLine("参数无效，请使用 --help 查看可选参数。");
    return 2;
}
if (mode == "--help")
{
    Console.WriteLine("ZhAudit [--check | --strict | --self-test]");
    Console.WriteLine("默认生成报告。--check 在有疑似漏译或待复核项时返回 1，--strict 只在疑似漏译时返回 1。--self-test 仅运行规则自测。");
    return 0;
}
if (mode == "--self-test") return SelfChecks.Run();
var count = Inspector.Collect();
Directory.CreateDirectory(Inspector.Folder);
Inspector.Save("all.tsv", Inspector.Sites);
Inspector.Save("ascii.tsv", Inspector.Sites.Where(x => x.Origin is "xaml" or "cs" && Regex.IsMatch(x.Text, @"[a-zA-Z]")));
Inspector.Save("bindings.tsv", Inspector.Sites.Where(x => x.Origin is "binding" or "items" or "model" or "enum" or "direct"));
var results = Inspector.Sites.Select(s => (Site: s, Outcome: Rules.Classify(s)))
    .OrderBy(x => x.Site.Path, StringComparer.Ordinal).ThenBy(x => x.Site.Line)
    .ThenBy(x => x.Site.Origin, StringComparer.Ordinal).ToArray();
int Count(string level) => results.Count(x => x.Outcome.Level == level);
int Seen(params string[] kinds) => results.Count(x => kinds.Contains(x.Site.Origin));
int failed = Count("fail"), review = Count("review");
var stats = $"读取 {count} 个源文件，检查 {Seen("cs")} 个 C# 文案、{Seen("xaml")} 个 XAML 文案、{Seen("binding", "items")} 处数据绑定和列表赋值。";
var outcome = $"疑似漏译 {failed} 项，待复核 {review} 项。";
Console.WriteLine(stats);
Console.WriteLine(outcome);
var md = new StringBuilder();
md.AppendLine("# 管理器简体中文文案审查").AppendLine().AppendLine(stats).AppendLine().AppendLine(outcome).AppendLine();
md.AppendLine("原始作者资料、游戏和产品名、用户输入、文件路径、协议字段、技术编号及已有中文映射的检索值保留原文。此检查不执行管理器，不能证明运行时窗口、第三方内容、系统对话框、视觉截断或辅助功能的最终显示效果。").AppendLine();
md.AppendLine("扫描器读取 DivaModManager 目录内的生产 C# 与 XAML，排除构建产物、第三方目录和隐藏目录。数据绑定只按源文件可解析的模型和成员静态判断。待复核表示需要检查显示路径。").AppendLine();
md.AppendLine("[疑似漏译](fail.tsv) · [待复核](review.tsv) · [过滤记录](skip.tsv) · [绑定索引](bindings.tsv) · [全部记录](all.tsv)").AppendLine();
foreach (var level in new[] { "fail", "review", "skip" })
{
    var group = results.Where(x => x.Outcome.Level == level).ToArray();
    var rows = group.Select(x => x.Site.Tsv + "\t" + x.Outcome.Rule + "\t" + x.Outcome.Remain).Prepend("file\tline\tmember\tkind\tcontext\ttext\tsource\tresolved\trule\tremain");
    File.WriteAllLines(Path.Combine(Inspector.Folder, level + ".tsv"), rows, new UTF8Encoding(true));
    if (level == "skip") continue;
    var title = level == "fail" ? "疑似漏译" : "待复核";
    md.AppendLine($"## {title}").AppendLine();
    if (group.Length == 0) { md.AppendLine("本次未发现。").AppendLine(); continue; }
    var summary = string.Join("，", group.GroupBy(x => x.Outcome.Rule).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()} 项"));
    Console.WriteLine(summary);
    md.AppendLine(summary).AppendLine();
    foreach (var files in group.GroupBy(x => x.Site.Path))
    {
        Console.WriteLine($"{title,-4} {files.Count(),4}  {files.Key}");
        md.AppendLine($"### {files.Key}").AppendLine();
        foreach (var x in files)
        {
            var s = x.Site;
            var label = Site.Clean(s.Text);
            if (label.Length > 165) label = label[..162] + "…";
            md.AppendLine($"- [第 {s.Line} 行](../../DivaModManager/{s.Path}#L{s.Line}) · {x.Outcome.Rule} · {System.Net.WebUtility.HtmlEncode(label)}");
        }
        md.AppendLine();
    }
}
File.WriteAllText(Path.Combine(Inspector.Folder, "report.md"), md.ToString(), new UTF8Encoding(false));
Console.WriteLine("报告已写入 artifacts/zh-audit/report.md");
return mode == "--check" && failed + review > 0 || mode == "--strict" && failed > 0 ? 1 : 0;
