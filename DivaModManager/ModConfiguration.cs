using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Syntax;

namespace DivaModManager
{
    // Edit one root value in place in the TOML text. Keep every other field,
    // table, author comment, newline and the original UTF-8 BOM intact.
    internal sealed class ModConfiguration
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly string path;
        private readonly byte[] bytes;
        private readonly string source;
        private readonly TomlTable values;
        private readonly bool bom;

        internal ModConfiguration(string path)
        {
            this.path = path;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("配置文件是链接，未改动原文件。");
            bytes = File.ReadAllBytes(path);
            bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
            var start = bom ? Encoding.UTF8.Preamble.Length : 0;
            source = Utf8.GetString(bytes, start, bytes.Length - start);
            if (String.IsNullOrWhiteSpace(source) || !Toml.TryToModel(source, out values, out _))
                throw new InvalidDataException("配置为空或 TOML 无效，未改动原文件。");
        }

        internal bool Enabled => !values.TryGetValue("enabled", out var raw) ||
            (raw is bool active ? active : throw new InvalidDataException("enabled 必须为 true 或 false。"));

        internal string ContentStamp => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

        internal void CheckModsFolder(string folder)
        {
            if (!values.TryGetValue("mods", out var value))
                return;
            if (value is not string relative || String.IsNullOrWhiteSpace(relative) ||
                !String.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(relative, Path.GetDirectoryName(path))),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("加载器的 mods 指向其他目录，未改动配置。");
        }

        internal string[] Priority
        {
            get
            {
                if (!values.TryGetValue("priority", out var raw))
                    return Array.Empty<string>();
                if (raw is not TomlArray array || array.Any(item => item is not string))
                    throw new InvalidDataException("priority 必须是目录名数组。");
                return array.Cast<string>().Where(s => !String.IsNullOrWhiteSpace(s)).ToArray();
            }
        }

        internal Change SetEnabled(bool enabled) =>
            Enabled == enabled ? null : Prepare("enabled", enabled ? "true" : "false");

        internal string[] ResourceIncludes
        {
            get
            {
                if (values.TryGetValue("dll", out var dll) && dll is not TomlArray { Count: 0 })
                    throw new InvalidDataException("配置声明了插件，请按作者说明安装并核对 dll。");
                if (!values.TryGetValue("include", out var raw))
                    return Array.Empty<string>();
                if (raw is not TomlArray paths || paths.Any(item => item is not string s || String.IsNullOrWhiteSpace(s)))
                    throw new InvalidDataException("include 必须是有效的目录名数组。");
                return paths.Cast<string>().ToArray();
            }
        }

        // Keep commented-out choices inside the array. Insert the separator
        // before an inline comment, never at the end of the comment text.
        internal Change AppendIncludes(string[] additions)
        {
            var previous = ResourceIncludes;
            var text = Toml.FromModel(new TomlTable { ["include"] = additions });
            var literal = text[(text.IndexOf('=') + 1)..].Trim();
            if (!values.ContainsKey("include"))
                return Prepare("include", literal);

            if (RootValue("include") is not ArraySyntax array)
                throw new InvalidDataException("无法定位 include 数组。");
            var last = array.Items.LastOrDefault();
            var pos = array.CloseBracket.Span.Start.Offset;
            var content = literal[1..^1].Trim();
            var next = source;
            var line = source.LastIndexOf('\n', pos) + 1;
            var indent = source[line..pos];
            if (String.IsNullOrWhiteSpace(indent))
                content = "    " + content + (last?.Comma != null ? "," : "") +
                    (source.Contains("\r\n") ? "\r\n" : "\n") + indent;
            else if (last != null && !Char.IsWhiteSpace(source[pos - 1]))
                content = " " + content;
            next = next.Insert(pos, content);
            if (last != null && last.Comma == null)
                next = next.Insert(last.Value.Span.End.Offset + 1, ",");
            if (!Toml.TryToModel(next, out TomlTable check, out _) ||
                !check.TryGetValue("include", out var raw) || raw is not TomlArray paths ||
                !paths.SequenceEqual(previous.Concat(additions)))
                throw new InvalidDataException("新增 include 未通过核对，原配置保持不变。");
            return new Change(path, bytes, Utf8.GetBytes(bom ? "\uFEFF" + next : next));
        }

        private ValueSyntax RootValue(string field) => Toml.Parse(source).KeyValues.FirstOrDefault(pair =>
        {
            var span = pair.Key.Span;
            return source[span.Start.Offset..(span.End.Offset + 1)].Trim().Trim('"', '\'') == field;
        })?.Value;

        internal Change SetPriority(IEnumerable<string> names)
        {
            var desired = names.ToArray();
            if (Priority.SequenceEqual(desired, StringComparer.OrdinalIgnoreCase))
                return null;
            var text = Toml.FromModel(new TomlTable { ["priority"] = desired });
            return Prepare("priority", text[(text.IndexOf('=') + 1)..].Trim());
        }

        private Change Prepare(string field, string literal)
        {
            string next;
            if (values.ContainsKey(field))
            {
                var value = RootValue(field);
                if (value == null)
                    throw new InvalidDataException($"无法定位 {field}，未改动原文件。");
                var span = value.Span;
                next = source[..span.Start.Offset] + literal + source[(span.End.Offset + 1)..];
            }
            else
            {
                // Before the first table, so the key belongs to the root.
                next = field + " = " + literal + (source.Contains("\r\n") ? "\r\n" : "\n") + source;
            }
            if (!Toml.TryToModel(next, out TomlTable check, out _) || !check.ContainsKey(field))
                throw new InvalidDataException("新配置未通过 TOML 检查，未改动原文件。");
            return new Change(path, bytes, Utf8.GetBytes(bom ? "\uFEFF" + next : next));
        }

        internal sealed record Change(string Path, byte[] Before, byte[] After)
        {
            internal void Apply() => WriteAtomic(Path, After, Before);
            internal void Undo() => WriteAtomic(Path, Before, After);
        }

        internal static void WriteAtomic(string path, byte[] content, byte[] expected = null, bool createOnly = false)
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, content);
                if (!createOnly && File.Exists(path))
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                        expected != null && !File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
                        throw new IOException("配置已被其他程序修改，请刷新后重试。");
                    File.Replace(temporary, path, null);
                }
                else if (expected != null)
                    throw new IOException("配置已被移动，请刷新后重试。");
                else
                    File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        internal static void ApplyAll(IEnumerable<Change> edits)
        {
            var pending = edits.Where(edit => edit != null).ToArray();
            var applied = new Stack<Change>();
            try
            {
                foreach (var edit in pending)
                {
                    edit.Apply();
                    applied.Push(edit);
                }
            }
            catch (Exception original)
            {
                var failed = new List<string>();
                while (applied.TryPop(out var edit))
                {
                    try { edit.Undo(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add(edit.Path); }
                }
                if (failed.Count > 0)
                    throw new IOException($"应用配置失败，以下文件未能还原。请检查 {String.Join("、", failed)}", original);
                throw;
            }
        }
    }
}
