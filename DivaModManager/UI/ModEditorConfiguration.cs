using System;
using System.IO;
using System.Text;
using Tomlyn;
using Tomlyn.Model;

namespace DivaModManager.UI
{
    // The editor must still open broken TOML, so validation belongs on save.
    internal sealed class ModEditorConfiguration
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly string root;
        private readonly string name;
        private readonly byte[] original;
        private readonly bool bom;
        internal string Text { get; }
        internal int? ErrorOffset { get; private set; }

        internal ModEditorConfiguration(string mods, string modName)
        {
            root = mods;
            name = modName;
            original = File.ReadAllBytes(ModEditorFiles.ModFile(root, name, "config.toml"));
            bom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble);
            var start = bom ? Encoding.UTF8.Preamble.Length : 0;
            try { Text = Utf8.GetString(original, start, original.Length - start); }
            catch (DecoderFallbackException error)
            {
                throw new InvalidDataException("配置文件不是有效的 UTF-8 文本，请先核对文件编码。", error);
            }
        }

        internal void Save(string text)
        {
            ErrorOffset = null;
            if (String.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("配置不能为空。");
            if (!Toml.TryToModel(text, out TomlTable model, out var errors))
            {
                if (errors.Count == 0)
                    throw new InvalidDataException("配置格式有误，请检查引号、括号和等号。");
                var start = errors[0].Span.Start;
                ErrorOffset = Math.Clamp(start.Offset, 0, text.Length);
                throw new InvalidDataException($"第 {start.Line + 1} 行第 {start.Column + 1} 列附近的格式有误，请检查引号、括号和等号。");
            }
            if (model.TryGetValue("enabled", out var enabled) && enabled is not bool)
                throw new InvalidDataException("启用开关 enabled 只能填写 true 或 false，不加引号。");

            // TextBox can introduce CRLF when editing an LF file. Preserve the author's newline style.
            if (!Text.Contains('\r') && Text.Contains('\n'))
                text = text.Replace("\r\n", "\n");
            else if (Text.Contains("\r\n") && !Text.Replace("\r\n", "").Contains('\n'))
                text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
            var path = ModEditorFiles.ModFile(root, name, "config.toml");
            ModConfiguration.WriteAtomic(path, Utf8.GetBytes(bom ? "\uFEFF" + text : text), original);
        }
    }
}
