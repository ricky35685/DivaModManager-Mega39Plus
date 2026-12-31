using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ZhAudit;

internal sealed record Site(string Path, int Line, string Owner, string Origin, string Context, string Text, string Code, string Resolved = "")
{
    public static string Clean(string s) => Regex.Replace(s, @"\s+", " ").Trim();
    static string Cell(string s)
    {
        s = Clean(s);
        return s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
    public string Tsv => string.Join("\t", new[] { Path, Line.ToString(), Owner, Origin, Context, Text, Code, Resolved }.Select(Cell));
}

internal static class Inspector
{
    // Delay locating the repository so the in-memory self-test also works in isolation.
    private static readonly Lazy<string> Repository = new(FindRepository);
    public static string Folder => Path.Combine(Repository.Value, "artifacts", "zh-audit");
    private static string Root => Path.Combine(Repository.Value, "DivaModManager");
    private static string FindRepository()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "DivaModManager.sln")) &&
                    File.Exists(Path.Combine(dir.FullName, "DivaModManager", "DivaModManager.csproj")))
                    return dir.FullName;
        throw new DirectoryNotFoundException("找不到管理器源项目，请在仓库根目录运行。");
    }
    public static readonly List<Site> Sites = [];
    public static readonly HashSet<string> Bindings = new(StringComparer.Ordinal);
    public static readonly HashSet<string> EnumTypes = new(StringComparer.Ordinal);
    public static readonly Dictionary<string, HashSet<string>> MemberTypes = new(StringComparer.Ordinal);
    static void AddType(string id, string type)
    {
        if (!MemberTypes.TryGetValue(id, out var types)) MemberTypes[id] = types = new(StringComparer.Ordinal);
        types.Add(type.TrimEnd('?').Split('.').Last());
    }
    private static IEnumerable<string> Walk(DirectoryInfo directory)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (entry.Name.StartsWith('.') || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (entry is DirectoryInfo sub)
            {
                if (sub.Name is "bin" or "obj" or "ThirdParty") continue;
                foreach (var file in Walk(sub)) yield return file;
            }
            else if (entry.Extension is ".cs" or ".xaml")
                yield return Path.GetRelativePath(Root, entry.FullName).Replace('\\', '/');
        }
    }
    public static string[] SourceFiles() => Walk(new DirectoryInfo(Root)).Order(StringComparer.Ordinal).ToArray();

    static string Owner(SyntaxNode node) =>
        node.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().FirstOrDefault() switch
        {
            MethodDeclarationSyntax m => m.Identifier.Text,
            ConstructorDeclarationSyntax c => c.Identifier.Text,
            PropertyDeclarationSyntax p => p.Identifier.Text,
            FieldDeclarationSyntax f => f.Declaration.Variables.First().Identifier.Text,
            ClassDeclarationSyntax c => c.Identifier.Text,
            _ => ""
        };
    static string Tag(SyntaxNode node, SemanticModel model)
    {
        foreach (var n in node.Ancestors()) switch (n)
            {
                case AttributeSyntax attr: return $"Attribute:{attr.Name}";
                case InvocationExpressionSyntax
                { Expression: MemberBindingExpressionSyntax { Name.Identifier.ValueText: "Replace" } } conditional:
                    return conditional.ArgumentList.Arguments.FirstOrDefault()?.Span.Contains(node.Span) == true
                        ? "Compare:Replace" : "Call:Replace";
                case InvocationExpressionSyntax i when i.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Replace" } m:
                    // The pattern is structural. The replacement can be a visible, untranslated message.
                    int pattern = m.Expression.ToString() is "Regex" or "System.Text.RegularExpressions.Regex" ? 1 : 0;
                    if (i.ArgumentList.Arguments.ElementAtOrDefault(pattern)?.Span.Contains(node.Span) == true)
                        return "Compare:Replace";
                    return "Call:Replace";
                case InvocationExpressionSyntax i when i.Expression.ToString().Length > 70 && i.Expression is MemberAccessExpressionSyntax m:
                    return $"Call:.{m.Name}";
                case InvocationExpressionSyntax i: return $"Call:{i.Expression}";
                case ObjectCreationExpressionSyntax o: return $"New:{o.Type}";
                case ArgumentSyntax when n.Parent?.Parent is ImplicitObjectCreationExpressionSyntax implicitNew:
                    return model.GetTypeInfo(implicitNew).Type?.ToDisplayString() == "System.Text.RegularExpressions.Regex"
                        ? "New:Regex" : "New:implicit";
                case AssignmentExpressionSyntax a when a.Left.Span.Contains(node.Span): return "Index:Key";
                case AssignmentExpressionSyntax a: return $"Set:{a.Left}";
                case VariableDeclaratorSyntax v: return $"Var:{v.Identifier}";
                case ElementAccessExpressionSyntax e: return $"Index:{e.Expression}";
                case InterpolationSyntax: return "Interpolation";
                case ConstantPatternSyntax or CaseSwitchLabelSyntax: return "Compare:Pattern";
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.EqualsExpression) || b.IsKind(SyntaxKind.NotEqualsExpression): return "Compare:Binary";
                case ReturnStatementSyntax: return "Return";
                case ThrowStatementSyntax: return "Throw";
                case ArrowExpressionClauseSyntax: return "Arrow";
                case MemberDeclarationSyntax: return "Declare";
            }
        return "Other";
    }
    static string Line(SyntaxNode n, string[] lines)
    {
        var span = n.GetLocation().GetLineSpan();
        return lines[span.StartLinePosition.Line];
    }
    static string ResolvedType(SemanticModel model, SyntaxNode n)
    {
        var expr = n switch
        {
            InterpolationSyntax i => i.Expression,
            MemberAccessExpressionSyntax m => m.Expression,
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax m } => m.Expression,
            AssignmentExpressionSyntax a => a.Right,
            IdentifierNameSyntax id => id,
            _ => null
        };
        if (expr is null) return "";
        ITypeSymbol? type = model.GetTypeInfo(expr).Type;
        if (type is INamedTypeSymbol nt && nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) type = nt.TypeArguments[0];
        if (type is null || type.TypeKind == TypeKind.Error) return "";
        bool isEnum = type.TypeKind == TypeKind.Enum || type.SpecialType == SpecialType.System_Enum
            || type is ITypeParameterSymbol parameter && parameter.ConstraintTypes.Any(t => t.SpecialType == SpecialType.System_Enum);
        var prefix = isEnum ? "enum:" : "";
        for (var t = type; t is not null; t = t.BaseType) if (t.Name == "Exception") prefix = "exception:";
        return prefix + type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
    }
    static void ScanCs(SyntaxTree tree, SemanticModel model)
    {
        var file = tree.FilePath;
        var root = tree.GetRoot();
        var source = tree.GetText().ToString();
        var lines = source.Split('\n');
        foreach (var d in root.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error))
            Sites.Add(new(file, d.Location.GetLineSpan().StartLinePosition.Line + 1, "", "parse", "C#", d.GetMessage(), ""));
        void Add(SyntaxNode n, string origin, string content, string? resolution = null)
        {
            var line = n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var resolved = resolution ?? (origin is "dynamic" or "stringify" or "exception" or "items" or "model" ? ResolvedType(model, n) : "");
            Sites.Add(new(file, line, Owner(n), origin, Tag(n, model), content, Line(n, lines), resolved));
        }
        foreach (var n in root.DescendantNodes())
        {
            switch (n)
            {
                case EnumDeclarationSyntax declaration:
                    EnumTypes.Add(declaration.Identifier.Text); break;
                case PropertyDeclarationSyntax prop:
                    AddType(prop.Identifier.Text, prop.Type.ToString()); break;
                case RecordDeclarationSyntax rec when rec.ParameterList is not null:
                    foreach (var p in rec.ParameterList.Parameters) if (p.Type is not null) AddType(p.Identifier.Text, p.Type.ToString()); break;
                case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression):
                    Add(n, "cs", lit.Token.ValueText); break;
                case InterpolatedStringExpressionSyntax i:
                    Add(n, "cs", string.Concat(i.Contents.Select(c => c is InterpolatedStringTextSyntax t ? t.TextToken.ValueText : "{}"))); break;
                case InterpolationFormatClauseSyntax format:
                    Add(n, "format", format.FormatStringToken.ValueText); break;
                case MemberAccessExpressionSyntax m when m.Name.Identifier.Text is "Message" or "InnerException" or "StackTrace":
                    if (!m.Ancestors().OfType<CatchFilterClauseSyntax>().Any()) Add(n, "exception", m.ToString());
                    break;
                case MemberAccessExpressionSyntax m when file.StartsWith("UI/") && m.Name.Identifier.Text is
                    "FormatVariant" or "PrimaryCategory" or "DetectedCategories" or "PostType" or "CategoryName" or "Confidence" or "Evidence" or "cat" or "SearchAliases" or "FormatSearchText":
                    Add(n, "model", m.ToString(), ModelUse(m, model)); break;
                case AssignmentExpressionSyntax a when a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ItemsSource" }
                    or IdentifierNameSyntax { Identifier.ValueText: "ItemsSource" }:
                    Add(n, "items", a.Right.ToString()); break;
                case AssignmentExpressionSyntax a when file.EndsWith("EditWindow.xaml.cs", StringComparison.Ordinal) && a.Left.ToString() == "NameBox.Text":
                    Add(n, "loadout-edit", a.Right.ToString()); break;
                case AssignmentExpressionSyntax a when a.Left is MemberAccessExpressionSyntax
                { Name.Identifier.ValueText: "Content" or "Header" or "Title" or "ToolTip" or "Text" }
                    or IdentifierNameSyntax { Identifier.ValueText: "Content" or "Header" or "Title" or "ToolTip" or "Text" }:
                    var type = ResolvedType(model, a);
                    if (type.StartsWith("enum:") || type.StartsWith("exception:") || type == "bool")
                        Add(n, "direct", a.Right.ToString(), type);
                    break;
                case ObjectCreationExpressionSyntax creation when creation.Type.ToString().EndsWith("EditWindow", StringComparison.Ordinal)
                    && creation.ArgumentList?.Arguments.Count == 2 && creation.ArgumentList.Arguments[1].Expression.IsKind(SyntaxKind.FalseLiteralExpression):
                    Add(n, "loadout-source", creation.ArgumentList.Arguments[0].Expression.ToString()); break;
                case MemberBindingExpressionSyntax m when m.Name.Identifier.Text is "Message" or "InnerException" or "StackTrace":
                    Add(n, "exception", m.Parent!.ToString()); break;
                case InvocationExpressionSyntax inv:
                    string call = inv.Expression.ToString();
                    if (Regex.IsMatch(call, @"(?:^|\.)MessageBox\.Show$"))
                        Add(n, "system", call);
                    else if (EnumProjection.IsEnumSource(inv, model))
                        Add(n, "enum", call, EnumProjection.IsTranslated(inv, model) ? "ModDisplay.Label" : "raw");
                    else if (Regex.IsMatch(call, @"(?:^|\.)(?:exception|error|ex|e)\.ToString$"))
                        Add(n, "exception", call);
                    else if (Regex.IsMatch(call, @"\.(?:ToShortDateString|ToLongDateString|ToShortTimeString|ToLongTimeString)$"))
                        Add(n, "culture", call);
                    else if (call.EndsWith(".ToString") && inv.ArgumentList.Arguments.Count == 0)
                        Add(n, "stringify", call);
                    break;
                case InterpolationSyntax interpolation when interpolation.Expression is IdentifierNameSyntax id &&
                    id.Identifier.Text is "ex" or "exception" or "error" or "e":
                    Add(n, "exception", interpolation.Expression.ToString()); break;
                case InterpolationSyntax interpolation:
                    Add(n, "dynamic", interpolation.Expression.ToString()); break;
                case IdentifierNameSyntax id when id.Identifier.Text is "ex" or "exception" or "error" or "e" &&
                    id.Parent is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.AddExpression) &&
                    id.Ancestors().OfType<CatchClauseSyntax>().Any(c => c.Declaration?.Identifier.Text == id.Identifier.Text):
                    Add(n, "exception", id.ToString()); break;
            }
        }
    }

    private static string ModelUse(MemberAccessExpressionSyntax member, SemanticModel model)
    {
        if (member.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Count" }) return "count";
        if (member.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } &&
            model.GetSymbolInfo(call).Symbol is IMethodSymbol
            {
                Name: "Label" or "Evidence" or "Variant" or "Category", IsStatic: true,
                ReturnType.SpecialType: SpecialType.System_String
            } method && method.ContainingType.ToDisplayString() == "DivaModManager.ModDisplay")
            return "ModDisplay." + method.Name;
        return ResolvedType(model, member);
    }

    static readonly HashSet<string> UiAttributes = new(StringComparer.Ordinal)
    {
        "Title","Text","Content","Header","ToolTip","Watermark","PlaceholderText","ToolTipService.ToolTip",
        "AutomationProperties.Name","AutomationProperties.HelpText","AutomationProperties.ItemStatus",
        "AutomationProperties.ItemType","AutomationProperties.AcceleratorKey","AutomationProperties.AccessKey",
        "InputGestureText","Description","Label","Caption","Hint","Status","StringFormat","ContentStringFormat",
        "HeaderStringFormat","TargetNullValue","FallbackValue"
    };
    static bool Visible(string name) => UiAttributes.Contains(name) || name.EndsWith(".ToolTip") || name.EndsWith(".Header");
    static readonly Regex MarkupOptions = new(@"(?<![\w.])(FallbackValue|TargetNullValue|StringFormat)\s*=\s*(.*?)(?=,\s*[\w.]+\s*=|$)");
    static readonly Regex MarkupBinding = new(@"\{(?:Binding|TemplateBinding)\s+((?:Path\s*=\s*)?)([\w.\[\]]+)(?=[,}\s])");
    static void ScanXaml(string file, string source)
    {
        XDocument doc;
        try { doc = XDocument.Parse(source, LoadOptions.SetLineInfo); }
        catch (XmlException ex) { Sites.Add(new(file, ex.LineNumber, "", "parse", "XAML", ex.Message, "")); return; }
        var lines = source.Split('\n');
        foreach (var e in doc.Descendants())
        {
            var name = e.Name.LocalName;
            string OwnerId(XElement element) => element.Attributes().FirstOrDefault(a => a.Name.LocalName is "Name" or "Key" &&
                (a.Name.NamespaceName.Length > 0 || !a.Name.LocalName.Contains('.')))?.Value ?? "";
            var owner = e.AncestorsAndSelf().Select(OwnerId).FirstOrDefault(value => value.Length != 0) ?? name;
            void Add(XObject n, string kind, string context, string text, string resolved = "")
            {
                int line = ((IXmlLineInfo)n).LineNumber;
                Sites.Add(new(file, line, owner, kind, name + "." + context, text, lines[Math.Clamp(line - 1, 0, lines.Length - 1)], resolved));
            }
            void Binding(XObject n, string context, string path)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                Bindings.Add(path.Split('.').Last());
                var converted = n is XAttribute attr && Regex.IsMatch(attr.Value, @"(?:^|[,\s])Converter\s*=")
                    || name == "Binding" && e.Attribute("Converter") != null;
                Add(n, "binding", context, path, converted ? "converter" : "");
            }
            foreach (var attr in e.Attributes())
            {
                var key = attr.Name.LocalName;
                var value = attr.Value.Trim();
                if (key == "Value" && name is "Setter" or "Trigger" or "Condition") key = e.Attribute("Property")?.Value ?? key;
                if (key is "DisplayMemberPath" or "TextSearch.TextPath" || name == "Binding" && key == "Path") { Binding(attr, key, value); continue; }
                if (value.StartsWith('{') && !value.StartsWith("{}"))
                {
                    if ((key == "ToolTip" || key == "AutomationProperties.Name") && Regex.IsMatch(value, @"^\{Binding\s*\}$") &&
                        e.Descendants().Any(x => x.Name.LocalName == "DataTrigger" && x.Attribute("Value")?.Value is string old && Regex.IsMatch(old, @"[a-zA-Z]")))
                        Add(attr, "fallback", key, "原始绑定未使用已转换文本");
                    if (Visible(key) || key is "Binding" or "ItemsSource" or "SelectedItem" or "SelectedValue")
                    {
                        var matches = MarkupBinding.Matches(value);
                        foreach (Match match in matches) Binding(attr, key, match.Groups[2].Value);
                        if (matches.Count == 0 && value.Contains("Binding", StringComparison.Ordinal))
                            foreach (Match match in Regex.Matches(value, @"[,\s]Path\s*=\s*([\w.\[\]]+)")) Binding(attr, key, match.Groups[1].Value);
                    }
                    foreach (Match match in MarkupOptions.Matches(value.EndsWith('}') ? value[..^1] : value))
                        Add(attr, "xaml", key + "." + match.Groups[1].Value, match.Groups[2].Value);
                    continue;
                }
                if (Visible(key)) Add(attr, "xaml", key, value);
            }
            foreach (var txt in e.Nodes().OfType<XText>())
                if (!string.IsNullOrWhiteSpace(txt.Value) && name is not ("FontFamily" or "Path" or "Geometry" or "SolidColorBrush" or "Color" or "DrawingBrush"))
                    Add(txt, "xaml", "Body", txt.Value);
        }
    }
    public static int Collect()
    {
        var files = SourceFiles();
        if (!files.Any(f => f.EndsWith(".cs", StringComparison.Ordinal)) ||
            !files.Any(f => f.EndsWith(".xaml", StringComparison.Ordinal)))
            throw new IOException("未找到 C# 或 XAML 源文件，无法执行完整检查。");
        Parse(files.Select(file => (file, File.ReadAllText(Path.Combine(Root, file), Encoding.UTF8))));
        return files.Length;
    }
    public static void Parse(IEnumerable<(string file, string source)> documents)
    {
        var trees = new List<SyntaxTree>();
        foreach (var (file, source) in documents)
        {
            if (file.EndsWith(".xaml")) ScanXaml(file, source);
            else trees.Add(CSharpSyntaxTree.ParseText(source, path: file));
        }
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.") || Path.GetFileName(p) == "netstandard.dll")
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("StaticAnalysisOnly", trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        foreach (var tree in trees) ScanCs(tree, compilation.GetSemanticModel(tree));
    }
    public static void Save(string name, IEnumerable<Site> items)
    {
        File.WriteAllLines(Path.Combine(Folder, name),
            items.Select(x => x.Tsv).Prepend("file\tline\tmember\tkind\tcontext\ttext\tsource\tresolved"),
            new UTF8Encoding(true));
    }
}
