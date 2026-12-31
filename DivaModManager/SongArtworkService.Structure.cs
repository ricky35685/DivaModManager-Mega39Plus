using MikuMikuLibrary.IO;
using MikuMikuLibrary.Sprites;
using MikuMikuLibrary.Textures;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;

namespace DivaModManager
{
    public sealed partial class SongArtworkService
    {
        // Read-only fast path for classic little-endian SPR/TXP. The layout
        // matches the bundled MikuMikuLibrary (Sprites/SpriteSet, Sprite and
        // Textures/TextureSet, Texture, SubTexture). Avoid copying every mip
        // into a second large object just to check a rectangle. For other
        // formats, previews and edits, keep using the library's full decoder.
        private static SpriteSetStructureSnapshot ReadSpriteStructure(MemoryStream stream)
        {
            ReadOnlySpan<byte> bytes = stream.GetBuffer().AsSpan(0, (int)stream.Length);
            if (bytes.Length >= 32 && Integer(bytes, 0) == 0)
            {
                var txp = bytes[Integer(bytes, 4)..];
                if (Integer(txp, 0) == 0x03505854)
                    return ClassicStructure(bytes, txp);
            }

            using var set = BinaryFile.Load<SpriteSet>(stream);
            // TextureSet has a separate finalizer and owns the pixel buffers.
            using var textures = set.TextureSet;
            return new SpriteSetStructureSnapshot(
                set.Sprites.Select(s => new SpriteStructureSnapshot(s.Name, s.TextureIndex, s.X, s.Y, s.Width, s.Height)).ToArray(),
                textures.Textures.Select(t => new TextureStructureSnapshot(t.Width, t.Height)).ToArray());
        }

        private static int Integer(ReadOnlySpan<byte> bytes, int offset) =>
            BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

        private static SpriteSetStructureSnapshot ClassicStructure(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> txp)
        {
            var textureCount = Integer(txp, 4);
            var count = Integer(bytes, 12);
            if (textureCount is < 0 or > 65536 || count is < 0 or > 65536)
                throw new InvalidDataException("图片档中的索引数量不正确。");

            var offsets = txp.Slice(12, textureCount * 4);
            var records = bytes.Slice(Integer(bytes, 16), count * 40);
            var names = bytes.Slice(Integer(bytes, 24), count * 4);
            if (Integer(bytes, 28) != 0)
                _ = bytes.Slice(Integer(bytes, 28), count * 8);

            var sprites = new SpriteStructureSnapshot[count];
            for (var i = 0; i < count; i++)
            {
                var record = records.Slice(i * 40, 40);
                var nameOffset = Integer(names, i * 4);
                var name = String.Empty;
                if (nameOffset != 0)
                {
                    var data = bytes[nameOffset..];
                    var end = data[..Math.Min(data.Length, 4096)].IndexOf((byte)0);
                    if (end < 0)
                        throw new InvalidDataException("图片名称过长或不完整。");
                    name = Encoding.UTF8.GetString(data[..end]);
                }
                sprites[i] = new SpriteStructureSnapshot(name, BinaryPrimitives.ReadUInt32LittleEndian(record),
                    BinaryPrimitives.ReadSingleLittleEndian(record[24..]), BinaryPrimitives.ReadSingleLittleEndian(record[28..]),
                    BinaryPrimitives.ReadSingleLittleEndian(record[32..]), BinaryPrimitives.ReadSingleLittleEndian(record[36..]));
            }
            var textures = new TextureStructureSnapshot[textureCount];
            for (var i = 0; i < textureCount; i++)
                textures[i] = ClassicTexture(txp[Integer(offsets, i * 4)..]);
            return new SpriteSetStructureSnapshot(sprites, textures);
        }

        private static TextureStructureSnapshot ClassicTexture(ReadOnlySpan<byte> texture)
        {
            var levels = Integer(texture, 4);
            if (Integer(texture, 0) is not (0x04505854 or 0x05505854) || levels is < 1 or > 65536)
                throw new InvalidDataException("图集贴图头无效。");
            var offsets = texture.Slice(12, levels * 4);
            TextureStructureSnapshot first = null;
            for (var i = 0; i < levels; i++)
            {
                var level = texture[Integer(offsets, i * 4)..];
                var width = Integer(level, 4);
                var height = Integer(level, 8);
                var format = (TextureFormat)Integer(level, 12);
                var length = Integer(level, 20);
                if (Integer(level, 0) != 0x02505854 || width <= 0 || height <= 0 ||
                    length <= 0 || length > level.Length - 24 ||
                    length < TextureFormatUtilities.CalculateDataSize(width, height, format))
                    throw new InvalidDataException("图集贴图数据不完整。");
                first ??= new TextureStructureSnapshot(width, height);
            }
            return first;
        }
    }
}
