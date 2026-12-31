namespace ZhAudit;

internal static class SelfChecks
{
    public static int Run()
    {
        const string xaml = """
        <Window Title="Settings" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Grid>
            <Button Content="Update" ToolTip="Retry now" AutomationProperties.Name="Next" />
            <MenuItem Header="Exit" />
            <MenuItem Header="Home" InputGestureText="Enter" />
            <TextBlock Text="Failed to read config.toml"/>
            <TextBlock Text="Mods"/>
            <TextBlock Text="True"/>
            <TextBlock Text="更新 enabled"/>
            <TextBlock Text="Loading_status now"/>
            <TextBlock Text="显示 Unknown"/>
            <TextBlock Text="{Binding IsReady}" ToolTip="{Binding IsReady, Converter={StaticResource ReadyLabel}}"/>
            <TextBlock Text="https://example.org/ Open settings"/>
            <TextBlock Text="下載檔案"/>
            <TextBlock Text="再生する"/>
            <TextBlock Text="Редактировать"/>
            <TextBlock Text="{Binding Quantity,StringFormat={}{0:0.0 files}}"/>
            <TextBlock Text="{Binding Downloads,StringFormat={}{0:N0} files}" />
            <TextBlock Text="{Binding User,TargetNullValue=Nobody,FallbackValue=Missing}"/>
            <Label>Choose a file</Label>
            <Setter Property="Text" Value="SPOILER"/>
            <TextBlock Text="游戏目录中的 config.toml 已保存"/>
            <TextBlock Text="下载 Google Drive 文件到 DIVA"/>
            <TextBlock Text="Ctrl+S 保存"/>
            <TextBlock Text="更新 Setup 选项"/>
            <ComboBox DisplayMemberPath="DisplayName"/>
            <TextBlock Text="{Binding CategoryName}"/>
            <TextBlock Text="{Binding Classify}"/>
            <TextBlock Text="{Binding IsValid}"/>
            <DataTrigger Binding="{Binding IsValid}" Value="False" />
            <TextBlock Text="{Binding ElementName=Source, Path=PostType}"/>
            <TextBlock ToolTip="{Binding}">
              <TextBlock.Style>
                <DataTrigger Binding="{Binding}" Value="Default"><Setter Property="Text" Value="默认方案"/></DataTrigger>
              </TextBlock.Style>
            </TextBlock>
            <DataGridTextColumn Header="Rows" Binding="{Binding Number}"/>
            <MultiBinding StringFormat="{}{0} Downloads {1} Likes"/>
          </Grid>
        </Window>
        """;
        const string cs = """
        using System;
        enum State { Enabled, Disabled }
        record BatchResult(string Message);
        class Example
        {
            public State Classify { get; set; }
            public bool IsValid { get; set; }
            public bool IsReady { get; set; }
            [Display(Name="Start now")]
            public string DisplayName => "Unknown";
            public string Message { get; set; }
            void Test(Exception ex, string name, dynamic grid)
            {
                var key="https://example.org/";
                var path=System.IO.Path.Combine("root","config.toml");
                var text="en";
                var alternateTitle = "Try Access_Denied";
                var defaultName = "https://example.org/ Please log in";
                var level = "priority";
                if (grid.Header.Equals("Name")) return;
                if (text=="Protocol") return;
                if (text.StartsWith("game://")) return;
                grid.Text="Load failed";
                grid.Header=$"Label {name}";
                grid.Content="建议安装 .NET 10";
                grid.Filter="图片|*.png;*.gif;*.jpg";
                grid.ToolTip="下载自 GameBanana 或 Diva 云盘";
                grid.Text=$"{Classify}";
                grid.Text=$"{IsValid}";
                grid.Header=Classify;
                grid.Content=IsReady;
                grid.ToolTip=ex;
                grid.Text=name.Replace("Old text", "Empty name");
                grid.Text=Regex.Replace(name, "[A-Za-z]", "No results");
                grid.Text=grid.GetValue("field", "Fallback name");
                grid.Text=DateTime.Now.ToString("MMM 'Updated'");
                var result = ex;
                grid.Text=result.Message;
                var batch = new BatchResult("未改动此目录。");
                grid.Text=batch.Message;
                BatchResult.Review("Needs review");
                BatchResult.Done("Update complete");
                BatchResult.Skip("Already installed");
                BatchResult.Fail("Operation failed");
                grid.Text=$"{DivaModManager.ModDisplay.Label(Classify)} {grid.PrimaryCategory}";
                grid.Text=$"{3:0.0 downloads}";
                grid.Text=$"{DateTime.Now:yyyy-MM-dd HH:mm:ss}";
                var rename=new EditWindow(name,false);
                MessageBox.Show("Apply", "Title");
                Global.logger.WriteLine($"下载失败 {ex.Message}");
                Global.logger.WriteLine("Install failed");
                Global.logger.WriteLine("无法完成安装，请重试。");
                throw new InvalidOperationException("File unavailable");
            }
        }
        """;
        const string fields = """
        class Archive
        {
            string Text(string key) => key;
            string Read() => Text("display_name");
            string ReadNew() => Text("Display name unavailable");
        }
        """;
        const string feed = """
        class Feed
        {
            string Model(int id)
            {
                if (id == 1) return "Mod";
                throw new ArgumentOutOfRangeException("Unsupported game");
            }
        }
        """;
        const string edit = "class EditWindow { dynamic NameBox; public EditWindow(string name,bool folder) { NameBox.Text = name ?? string.Empty; } }";
        const string projections = """
        using System;
        using System.Linq;
        using static System.Enum;
        using E = System.Enum;
        namespace DivaModManager;
        static class ModDisplay { public static string Label(Enum value) => "已翻译"; }
        static class Other { public static string Label(Enum value) => value.ToString(); }
        class Browser
        {
            static string[] Labels<T>() where T : struct, Enum =>
                Enum.GetValues<T>().Select(value => ModDisplay.Label(value)).ToArray();
            static string[] Grouped() =>
                E.GetValues<State>().Select((v) => { return (ModDisplay.Label((v))); }).ToArray();
            static State[] Raw() => Enum.GetValues<State>();
            static string[] Names() => Enum.GetNames<State>();
            static object StaticImport() => GetValues<State>();
            static string[] Identity() => Enum.GetValues<State>().Select(value => value.ToString()).ToArray();
            static string[] Fake() => Enum.GetValues<State>().Select(value => Other.Label(value)).ToArray();
            static string[] Constant() => Enum.GetValues<State>().Select(value => ModDisplay.Label(State.Enabled)).ToArray();
            static string[] Dead() =>
                Enum.GetValues<State>().Select(value => { _ = ModDisplay.Label(value); return value.ToString(); }).ToArray();
            static string[] Partial() => Enum.GetValues<State>().Select(value =>
                value == State.Enabled ? ModDisplay.Label(value) : value.ToString()).ToArray();
            static void Display(dynamic grid, State state, State[] unconverted)
            {
                grid.Text = $"{ModDisplay.Label(state)} {state}";
                grid.ItemsSource = unconverted;
                grid.ItemsSource = Labels<State>();
            }
        }
        """;
        Inspector.Parse(new[] { ("UI/Synthetic.xaml", xaml), ("UI/Synthetic.cs", cs), ("UI/EditWindow.xaml.cs", edit),
            ("UI/Browser.cs", projections), ("SongPacks/DivaPackClient.cs", fields), ("FeedGenerator.cs", feed) });
        var rows = Inspector.Sites.Select(s => (s, Rules.Classify(s))).ToArray();
        var errors = rows.Where(x => x.s.Origin == "parse").Select(x => x.s.Text).ToList();
        int checks = 0;
        void CheckMetadata(string path, string owner, string call, string text)
        {
            var field = new Site(path, 1, owner, "cs", call, text, "");
            checks += 2;
            if (Contracts.Reason(field) == null) errors.Add($"未识别技术字段 {path} {owner} {text}");
            if (Contracts.Reason(field with { Context = "Set:Text" }) != null)
                errors.Add($"控件显示 {path} {owner} {text} 不应跳过复核");
        }
        CheckMetadata("Audio/CloudSongCatalog.cs", "Read", "Call:Items", "artists");
        CheckMetadata("Audio/CloudSongCatalog.cs", "VoiceNames", "Call:.Select", "KAITO");
        CheckMetadata("Audio/VocalSongNames.cs", "Resolve", "Call:Field", "songType");
        CheckMetadata("Audio/CloudSongPlayer.cs", "Command", "Call:JsonSerializer.SerializeToUtf8Bytes", "play");
        CheckMetadata("SongPacks/PublishedSong.cs", "Heading", "Call:Pattern", @"^\s*Song List");
        CheckMetadata("SongPacks/PublishedSong.cs", "From", "Set:stem", "Remix");
        CheckMetadata("SongPacks/TrackSheetClient.cs", "ReadAsync", "Var:query", "/gviz/tq?tqx=out:csv&headers=0&range=A1:L1001");
        void Expect(string level, params string[] samples)
        {
            foreach (string sample in samples)
            {
                checks++;
                var actual = rows.Where(x => x.s.Text == sample).Select(x => x.Item2.Level).Distinct().ToArray();
                if (!actual.Contains(level)) errors.Add($"{sample} 预期 {level}，实际 {string.Join('/', actual)}");
            }
        }
        Expect("fail", "Settings", "Update", "Retry now", "Next", "Exit", "Home", "Failed to read config.toml", "https://example.org/ Open settings", "{}{0:N0} files", "Nobody", "Missing", "Choose a file",
            "SPOILER", "更新 Setup 选项", "Rows", "{}{0} Downloads {1} Likes", "Unknown", "Load failed", "Label {}", "Apply", "Title", "Install failed", "File unavailable");
        Expect("review", "CategoryName", "Classify", "PostType", "Name", "MessageBox.Show", "ex.Message", "原始绑定未使用已转换文本", "name ?? string.Empty",
            "下載檔案", "再生する", "Редактировать", "{}{0:0.0 files}", "0.0 downloads");
        Expect("skip", "游戏目录中的 config.toml 已保存", "下载 Google Drive 文件到 DIVA", "Ctrl+S 保存", "Enter", "https://example.org/", "config.toml", "Protocol",
            "game://", "建议安装 .NET 10", "图片|*.png;*.gif;*.jpg", "下载自 GameBanana 或 Diva 云盘", "无法完成安装，请重试。", "DisplayName", "yyyy-MM-dd HH:mm:ss");
        Expect("fail", "Mods", "True", "更新 enabled", "Loading_status now", "显示 Unknown", "Start now", "Unsupported game");
        Expect("review", "Try Access_Denied", "https://example.org/ Please log in", "priority", "Empty name", "No results",
            "Fallback name", "MMM 'Updated'", "result.Message", "Display name unavailable", "grid.PrimaryCategory");
        Expect("skip", "Old text", "[A-Za-z]", "display_name", "Mod");
        Expect("skip", "batch.Message");
        Expect("fail", "Needs review", "Update complete", "Already installed", "Operation failed");
        foreach (var value in new[] { "Classify", "IsReady", "ex" })
        {
            checks++;
            if (!rows.Any(x => x.s.Origin == "direct" && x.s.Text == value && x.Item2.Level == "review"))
                errors.Add($"控件属性直接赋值 {value} 未复核");
        }
        checks++;
        var bindings = rows.Where(x => x.s.Origin == "binding" && x.s.Text == "IsReady").ToArray();
        if (bindings.Length != 2 || !bindings.Any(x => x.s.Context == "TextBlock.Text" && x.Item2.Level == "review")
            || !bindings.Any(x => x.s.Context == "TextBlock.ToolTip" && x.Item2.Level == "skip"))
            errors.Add("同一行其他属性的转换器不应掩盖未经转换的绑定");
        checks++;
        if (!rows.Any(x => x.s.Origin == "dynamic" && x.s.Text == "Classify" && x.Item2.Level == "review")) errors.Add("未识别字符串插值中的枚举");
        checks++;
        if (!rows.Any(x => x.s.Origin == "binding" && x.s.Text == "Classify" && x.Item2.Level == "review")) errors.Add("未识别 XAML 绑定中的枚举");
        checks++;
        if (!rows.Any(x => x.s.Origin == "dynamic" && x.s.Text == "IsValid" && x.Item2.Level == "review")) errors.Add("未识别布尔值插值");
        checks++;
        if (!rows.Any(x => x.s.Origin == "binding" && x.s.Text == "IsValid" && x.Item2.Level == "review")) errors.Add("未识别布尔值绑定");
        checks++;
        if (!rows.Any(x => x.s.Origin == "binding" && x.s.Text == "IsValid" && x.Item2.Level == "skip")) errors.Add("误报触发条件");
        void Projection(string owner, string expected)
        {
            checks++;
            var sites = rows.Where(x => x.s.Owner == owner && x.s.Origin == "enum").ToArray();
            if (sites.Length != 1 || sites[0].Item2.Level != expected)
                errors.Add($"{owner} 应恰好得到一个 {expected}，实际 {sites.Length} 项 {string.Join('/', sites.Select(x => x.Item2.Level))}");
        }
        Projection("Labels", "skip");
        Projection("Grouped", "skip");
        foreach (var method in new[] { "Raw", "Names", "StaticImport", "Identity", "Fake", "Constant", "Dead", "Partial" })
            Projection(method, "review");
        Expect("review", "state", "unconverted");
        Expect("skip", "Labels<State>()");
        checks++;
        if (rows.Any(x => x.s.Owner is "Labels" or "Grouped" && x.Item2.Level != "skip"))
            errors.Add("正确转换的枚举不应产生额外告警");
        foreach (var error in errors) Console.Error.WriteLine(error);
        Console.WriteLine($"静态规则自测 {checks} 项，失败 {errors.Count} 项。");
        return errors.Count == 0 ? 0 : 1;
    }
}
