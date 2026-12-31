using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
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
        private static readonly object WriteGate = new();
        private readonly string path;
        private readonly byte[] bytes;
        private readonly string source;
        private readonly DocumentSyntax syntax;
        private readonly TomlTable values;
        private readonly bool bom;

        internal ModConfiguration(string path)
        {
            this.path = path;
            byte[] snapshot = null;
            RetrySharing(() =>
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("配置文件是链接，未改动原文件。");
                snapshot = File.ReadAllBytes(path);
            });
            bytes = snapshot;
            bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
            var start = bom ? Encoding.UTF8.Preamble.Length : 0;
            try { source = Utf8.GetString(bytes, start, bytes.Length - start); }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("配置文件编码无效，请用 UTF-8 格式保存后重试。", ex);
            }
            syntax = Toml.Parse(source);
            if (String.IsNullOrWhiteSpace(source) || syntax.HasErrors || !Toml.TryToModel(syntax, out values, out _))
                throw new InvalidDataException("配置为空或 TOML 无效，未改动原文件。");
        }

        internal bool Enabled => !values.TryGetValue("enabled", out var raw) ||
            (raw is bool active ? active : throw new InvalidDataException("启用开关 enabled 必须为 true 或 false。"));

        // Display data is optional. A missing or nonstandard author/version must
        // not prevent the user from switching an otherwise valid mod on or off.
        internal string Author => values.TryGetValue("author", out var raw) ? raw switch
        {
            string name => name.Trim(),
            TomlArray authors => String.Join("、", authors.OfType<string>()
                .Select(name => name.Trim()).Where(name => name.Length > 0)),
            _ => ""
        } : "";

        internal string Version
        {
            get
            {
                if (!values.TryGetValue("version", out var raw))
                    return "";
                // Read a numeric version as written: 1.20 and 1.2 are distinct
                // versions even though they are the same floating-point number.
                if (raw is long or double && RootValue("version") is { } number)
                    return source.Substring(number.Span.Offset, number.Span.Length);
                return (raw as string)?.Trim() ?? "";
            }
        }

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
                    throw new InvalidDataException("加载顺序 priority 必须是目录名数组。");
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

        internal Change AppendIncludes(string[] additions)
        {
            var previous = ResourceIncludes;
            return SetPaths("include", previous, previous.Concat(additions).ToArray());
        }

        private ValueSyntax RootValue(string field) => syntax.KeyValues.FirstOrDefault(pair =>
            !pair.Key.DotKeys.Any() && pair.Key.Key switch
            {
                BareKeySyntax bare => bare.Key.Text == field,
                StringValueSyntax quoted => quoted.Value == field,
                _ => false
            })?.Value;

        internal Change SetPriority(IEnumerable<string> names) => SetPaths("priority", Priority, names.ToArray());

        private static bool IsSubsequence(string[] shorter, string[] longer)
        {
            int index = 0;
            foreach (var name in longer)
                if (index < shorter.Length && shorter[index] == name)
                    index++;
            return index == shorter.Length;
        }

        private static string Quote(string name, bool literal) =>
            literal && !name.Contains('\'') && !name.Any(Char.IsControl)
                ? "'" + name + "'" : new StringValueSyntax(name).Token.Text;

        private string Indentation(int position)
        {
            var prefix = source[(source.LastIndexOf('\n', position) + 1)..position];
            return String.IsNullOrWhiteSpace(prefix) ? prefix : null;
        }

        // Patch only the value tokens. Rebuilding a whole array destroys author
        // comments, disabled entries, quoted paths and the user's indentation.
        private Change SetPaths(string field, string[] previous, string[] desired)
        {
            if (desired.Any(String.IsNullOrWhiteSpace))
                throw new InvalidDataException($"配置项 {field} 不能包含空目录名。");
            if (previous.SequenceEqual(desired))
                return null;
            if (!values.ContainsKey(field))
                return Prepare(field, "[" + String.Join(", ", desired.Select(name => Quote(name, false))) + "]", desired);
            if (RootValue(field) is not ArraySyntax array)
                throw new InvalidDataException($"无法定位配置项 {field} 的目录列表。");

            var result = new StringBuilder(source.Length);
            int cursor = 0;
            void Edit(int start, int length, string replacement)
            {
                result.Append(source, cursor, start - cursor).Append(replacement);
                cursor = start + length;
            }

            var newline = source.Contains("\r\n") ? "\r\n" : "\n";
            var inserting = desired.Length > previous.Length && IsSubsequence(previous, desired);
            var removing = desired.Length < previous.Length && IsSubsequence(desired, previous);
            int index = 0;
            foreach (var item in array.Items)
            {
                var name = ((StringValueSyntax)item.Value).Value;
                if (String.IsNullOrWhiteSpace(name))
                    continue;
                var span = item.Value.Span;
                if (index == desired.Length || (removing && name != desired[index]))
                {
                    Edit(span.Offset, span.Length, "");
                    if (item.Comma != null)
                        Edit(item.Comma.Span.Offset, item.Comma.Span.Length, "");
                    continue;
                }

                var literal = source[span.Offset] == '\'';
                if (inserting && name != desired[index])
                {
                    var separator = Indentation(span.Offset) is string indent ? "," + newline + indent : ", ";
                    while (name != desired[index])
                        Edit(span.Offset, 0, Quote(desired[index++], literal) + separator);
                }
                if (name != desired[index])
                    Edit(span.Offset, span.Length, Quote(desired[index], literal));
                index++;
            }

            if (index < desired.Length)
            {
                var last = array.Items.LastOrDefault();
                bool trailingComma = last?.Comma != null;
                if (last != null && !trailingComma)
                    Edit(last.Value.Span.End.Offset + 1, 0, ",");
                var close = array.CloseBracket.Span.Offset;
                var literal = last != null && source[last.Value.Span.Offset] == '\'';
                var extra = desired.Skip(index).Select(name => Quote(name, literal));
                if (Indentation(close) is string closingIndent)
                {
                    var indent = (last == null ? null : Indentation(last.Value.Span.Offset)) ?? closingIndent + "    ";
                    var content = indent + String.Join("," + newline + indent, extra) +
                        (trailingComma ? "," : "") + newline;
                    Edit(close - closingIndent.Length, 0, content);
                }
                else
                {
                    var prefix = last != null && !Char.IsWhiteSpace(source[close - 1]) ? " " : "";
                    Edit(close, 0, prefix + String.Join(", ", extra) + (trailingComma ? "," : ""));
                }
            }

            return VerifyChange(field, result.Append(source, cursor, source.Length - cursor).ToString(), desired);
        }

        private Change Prepare(string field, string literal, string[] paths = null)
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
            return VerifyChange(field, next, paths);
        }

        private Change VerifyChange(string field, string next, string[] expectedPaths)
        {
            if (!Toml.TryToModel(next, out TomlTable check, out _) || !check.TryGetValue(field, out var raw))
                throw new InvalidDataException("新配置未通过 TOML 检查，未改动原文件。");
            if (expectedPaths != null && (raw is not TomlArray paths || paths.Any(item => item is not string) ||
                !paths.Cast<string>().Where(name => !String.IsNullOrWhiteSpace(name)).SequenceEqual(expectedPaths)))
                throw new InvalidDataException($"目录列表 {field} 未通过核对，原配置保持不变。");
            return new Change(path, bytes, Utf8.GetBytes(bom ? "\uFEFF" + next : next));
        }

        internal sealed record Change(string Path, byte[] Before, byte[] After)
        {
            internal string GuardRoot { get; init; }
            internal void Apply() => WriteAtomic(Path, After, Before, createOnly: Before == null, guardRoot: GuardRoot);
            internal void Undo()
            {
                if (Before != null)
                    WriteAtomic(Path, Before, After, guardRoot: GuardRoot);
                else
                    RemoveCreated(Path, After, GuardRoot);
            }
        }

        // ReplaceFileW leaves both names intact on 1175. With no backup requested,
        // 1176/1177 can leave the original path empty and the source still in place.
        private const int UnableToRemoveReplaced = unchecked((int)0x80070497);
        private const int UnableToMoveReplacement = unchecked((int)0x80070498);
        private const int UnableToMoveReplacement2 = unchecked((int)0x80070499);

        private static void RetrySharing(Action action, bool replacing = false)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { action(); return; }
                catch (IOException ex) when (ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
                    || replacing && ex.HResult == UnableToRemoveReplaced)
                {
                    if (attempt == 4)
                    {
                        if (ex.HResult == UnableToRemoveReplaced)
                            throw new IOException("仍无法替换配置文件，请检查文件占用和删除权限后重试。", ex);
                        throw new IOException("配置文件仍被占用，请关闭正在使用该文件的程序后重试。", ex);
                    }
                    Thread.Sleep(20 << attempt);
                }
            }
        }

        private static bool ExistsForWrite(string path, string guardRoot)
        {
            SongEditService.ValidatePathUnderRoot(guardRoot ?? Path.GetDirectoryName(path), path);
            FileAttributes attrs;
            try { attrs = File.GetAttributes(path); }
            catch (FileNotFoundException) { return false; }
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("配置文件路径是链接或目录，未改动原文件。");
            return true;
        }

        private static bool Matches(FileStream file, ReadOnlySpan<byte> expected)
        {
            if (file.Length != expected.Length)
                return false;
            Span<byte> buffer = stackalloc byte[4096];
            while (!expected.IsEmpty)
            {
                var next = buffer[..Math.Min(buffer.Length, expected.Length)];
                file.ReadExactly(next);
                if (!next.SequenceEqual(expected[..next.Length]))
                    return false;
                expected = expected[next.Length..];
            }
            return true;
        }

        // Keep the target read handle open through Replace/Delete to block in-place writes.
        private static void IfUnchanged(string path, byte[] expected, Action commit)
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!Matches(file, expected))
                throw new IOException("配置已被其他程序修改，请刷新后重试。");
            commit();
        }

        private static void RemoveCreated(string path, byte[] expected, string guardRoot)
        {
            path = Path.GetFullPath(path);
            lock (WriteGate)
                RetrySharing(() =>
                {
                    if (ExistsForWrite(path, guardRoot))
                        IfUnchanged(path, expected, () => File.Delete(path));
                });
        }

        internal static void WriteAtomic(string path, byte[] content, byte[] expected = null, bool createOnly = false,
            string guardRoot = null) =>
            WriteAtomic(path, content, expected, createOnly, guardRoot, File.Replace);

        internal static void WriteAtomic(string path, byte[] content, byte[] expected, bool createOnly,
            string guardRoot, Action<string, string, string> replace)
        {
            ArgumentNullException.ThrowIfNull(content);
            ArgumentNullException.ThrowIfNull(replace);
            if (createOnly && expected != null)
                throw new InvalidDataException("新建文件不能同时替换现有配置。");
            path = Path.GetFullPath(path);
            lock (WriteGate)
            {
                // A caller without an expected snapshot may replace an existing
                // file, but a missing target must stay create-only across retries.
                if (!ExistsForWrite(path, guardRoot) && expected == null)
                    createOnly = true;
                if (!createOnly && expected == null)
                    expected = File.ReadAllBytes(path);

                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var staged = false;
                var written = false;
                try
                {
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        staged = true;
                        output.Write(content);
                    }
                    written = true;

                    void CommitTemporary()
                    {
                        if (!ExistsForWrite(temporary, guardRoot))
                            throw new IOException("临时配置文件已被移动，请刷新后重试。");
                        // ReplaceFileW requires exclusive access to its source.
                        using (var file = File.OpenRead(temporary))
                            if (!Matches(file, content))
                                throw new IOException("临时配置文件已被其他程序修改，请刷新后重试。");
                        if (createOnly)
                        {
                            File.Move(temporary, path);
                            return;
                        }
                        try { replace(temporary, path, null); }
                        catch (IOException ex) when (ex.HResult is UnableToMoveReplacement or UnableToMoveReplacement2
                            && !File.Exists(path) && File.Exists(temporary))
                        {
                            staged = false;
                            throw new IOException($"原配置已不在原处，替换未完成。请手动核对保留的临时文件：{temporary}", ex);
                        }
                    }

                    RetrySharing(() =>
                    {
                        var exists = ExistsForWrite(path, guardRoot);
                        if (createOnly)
                        {
                            if (exists)
                                throw new IOException("配置文件已存在，未覆盖新文件。请刷新后重试。");
                            CommitTemporary();
                        }
                        else
                        {
                            if (!exists)
                                throw new IOException("配置已被移动，请刷新后重试。");
                            IfUnchanged(path, expected, CommitTemporary);
                        }
                        staged = false;
                    }, replacing: !createOnly);
                }
                finally
                {
                    if (staged)
                        RetrySharing(() =>
                        {
                            if (!ExistsForWrite(temporary, guardRoot))
                                return;
                            using var file = File.Open(temporary, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                            // A failed write can leave a prefix. Never delete unrelated data.
                            var length = written ? content.Length : (int)Math.Min(file.Length, content.Length);
                            if (Matches(file, content.AsSpan(0, length)))
                                File.Delete(temporary);
                        });
                }
            }
        }

        internal static void ApplyAll(IEnumerable<Change> edits)
        {
            var pending = edits.Where(edit => edit != null).ToArray();
            lock (WriteGate)
                Commit(pending);
        }

        private static void Commit(Change[] pending)
        {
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
                    catch (Exception ex) when (ModLoader.IsConfigError(ex)) { failed.Add(edit.Path); }
                }
                if (failed.Count > 0)
                    throw new IOException($"应用配置失败，以下文件未能还原。请检查 {String.Join("、", failed)}", original);
                throw;
            }
        }
    }
}
