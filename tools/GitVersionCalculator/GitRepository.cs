#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

#if NETSTANDARD
// Records only require this compiler marker; no newer runtime is needed.
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}
#endif

namespace GitVersionCalculator
{

/// <summary>A SHA-1 object id, stored by value instead of as a hex string.</summary>
internal readonly struct ObjectId : IEquatable<ObjectId>, IComparable<ObjectId>
{
    public const int Size = 20;
    // Big-endian, so comparing the fields in order sorts like the hex string.
    private readonly ulong a, b;
    private readonly uint c;
    private ObjectId(ulong a, ulong b, uint c) { this.a = a; this.b = b; this.c = c; }

    public static ObjectId Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Size) throw new InvalidDataException("Truncated object id.");
        uint c = ((uint)bytes[16] << 24) | ((uint)bytes[17] << 16) | ((uint)bytes[18] << 8) | bytes[19];
        return new ObjectId(U64(bytes, 0), U64(bytes, 8), c);
    }
    private static ulong U64(ReadOnlySpan<byte> bytes, int offset)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++) v = (v << 8) | bytes[offset + i];
        return v;
    }
    public static ObjectId Parse(string hex) => TryParse(hex.AsSpan(), out var id) ? id
        : throw new FormatException($"Expected {Size * 2} lowercase hex digits: '{hex}'.");
    public static bool TryParse(ReadOnlySpan<char> hex, out ObjectId id)
    {
        id = default;
        if (hex.Length != Size * 2) return false;
        Span<byte> bytes = stackalloc byte[Size];
        for (int i = 0; i < Size; i++)
        {
            int high = Nibble(hex[i * 2]), low = Nibble(hex[i * 2 + 1]);
            if ((high | low) < 0) return false;
            bytes[i] = (byte)((high << 4) | low);
        }
        id = Read(bytes);
        return true;
    }
    // Parses hex digits stored as ASCII bytes, as in commit and tag headers.
    public static bool TryParse(ReadOnlySpan<byte> hex, out ObjectId id)
    {
        Span<char> chars = stackalloc char[Size * 2];
        id = default;
        if (hex.Length != chars.Length) return false;
        for (int i = 0; i < chars.Length; i++) chars[i] = (char)hex[i];
        return TryParse(chars, out id);
    }
    private static int Nibble(char ch) => ch is >= '0' and <= '9' ? ch - '0' : ch is >= 'a' and <= 'f' ? ch - 'a' + 10 : -1;

    public void CopyTo(Span<byte> bytes)
    {
        for (int i = 0; i < 8; i++) { bytes[i] = (byte)(a >> (56 - i * 8)); bytes[8 + i] = (byte)(b >> (56 - i * 8)); }
        for (int i = 0; i < 4; i++) bytes[16 + i] = (byte)(c >> (24 - i * 8));
    }
    public override string ToString()
    {
        const string digits = "0123456789abcdef";
        Span<byte> bytes = stackalloc byte[Size];
        CopyTo(bytes);
        var chars = new char[Size * 2];
        for (int i = 0; i < Size; i++) { chars[i * 2] = digits[bytes[i] >> 4]; chars[i * 2 + 1] = digits[bytes[i] & 15]; }
        return new string(chars);
    }
    public bool Equals(ObjectId other) => a == other.a && b == other.b && c == other.c;
    public override bool Equals(object? obj) => obj is ObjectId other && Equals(other);
    // The bytes are a hash already, so any slice of them is well distributed.
    public override int GetHashCode() => (int)a;
    public int CompareTo(ObjectId other)
    {
        int r = a.CompareTo(other.a);
        if (r == 0) r = b.CompareTo(other.b);
        return r != 0 ? r : c.CompareTo(other.c);
    }
    public static bool operator ==(ObjectId x, ObjectId y) => x.Equals(y);
    public static bool operator !=(ObjectId x, ObjectId y) => !x.Equals(y);
}

/// <summary>Read-only subset of Git's SHA-1 object database. No executable or native dependencies.</summary>
/// <remarks>Dispose to close the pack files it keeps open.</remarks>
internal sealed class GitRepository : IDisposable
{
    public record GitObject(string Type, byte[] Data);
    public record Commit(ObjectId Id, ObjectId Tree, ObjectId[] Parents, long Time, string Message);
    public record Branch(string Ref, ObjectId Id)
    {
        public string FriendlyName => Ref.StartsWith("refs/heads/") ? Ref.Substring(11) : Ref.Substring(13);
        public string ShortName => FriendlyName.StartsWith("origin/") ? FriendlyName.Substring(7) : FriendlyName;
    }
    private record PackIndex(string Pack, byte[] Bytes, int Count);
    private readonly List<string> objectDirs = new();
    private readonly List<PackIndex> packs = new();
    private readonly Dictionary<ObjectId, GitObject> objects = new();
    private readonly Dictionary<(string Pack, long Offset), GitObject> packedObjects = new();
    // Open pack files, read by seeking to each object. Packs can be hundreds of megabytes, of
    // which only the objects read are needed. Reopening a pack per object is several times slower.
    private readonly Dictionary<string, FileStream> packStreams = new(StringComparer.Ordinal);
    private readonly Dictionary<ObjectId, Commit> commits = new();
    private readonly Dictionary<ObjectId, Dictionary<string, (string Mode, ObjectId Id)>> trees = new();
    private readonly Dictionary<(ObjectId Start, bool FirstParent), HashSet<ObjectId>> reachable = new();
    private readonly Dictionary<string, string> config = new(StringComparer.OrdinalIgnoreCase);
    public string Root { get; }
    public string GitDir { get; }
    public string CommonDir { get; }
    public string RelativeDirectory { get; }
    public Dictionary<string, string> Refs { get; } = new(StringComparer.Ordinal);
    public List<Branch> Branches { get; }
    public string? HeadRef { get; }
    public string? HeadId => ResolveRef("HEAD");
    public IEnumerable<string> Remotes => config.Keys.Where(k => k.StartsWith("remote.", StringComparison.OrdinalIgnoreCase))
        .Select(k => k.Substring(7, k.LastIndexOf('.') - 7)).Distinct(StringComparer.Ordinal);

    public GitRepository(string directory)
    {
        var requested = Path.GetFullPath(directory);
        var root = requested;
        while (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git")))
        {
            if (File.Exists(Path.Combine(root, "HEAD")) && Directory.Exists(Path.Combine(root, "objects"))) break;
            root = Path.GetDirectoryName(root) ?? throw new ArgumentException("Directory is not in a Git repository.");
        }
        Root = root;
        RelativeDirectory = RelativePath(root, requested).Replace('\\', '/');
        if (RelativeDirectory == ".") RelativeDirectory = "";
        var dotgit = Path.Combine(root, ".git");
        GitDir = Directory.Exists(dotgit) ? dotgit : File.Exists(dotgit)
            ? FullPath(File.ReadAllText(dotgit).Trim().Substring("gitdir:".Length).Trim(), root) : root;
        var commonFile = Path.Combine(GitDir, "commondir");
        CommonDir = File.Exists(commonFile) ? FullPath(File.ReadAllText(commonFile).Trim(), GitDir) : GitDir;
        ReadConfig(Path.Combine(CommonDir, "config"));
        if (GetConfig("extensions.objectformat") is { } format && format != "sha1")
            throw new NotSupportedException("Only SHA-1 Git repositories are supported.");
        if (GetConfig("extensions.refstorage") is { } storage && storage != "files")
            throw new NotSupportedException("Reftable reference storage is not supported.");
        if (File.Exists(Path.Combine(CommonDir, "shallow")))
            throw new NotSupportedException("Shallow history cannot produce reliable OpenTAP version counts. Use a full clone.");
        if (Directory.Exists(Path.Combine(CommonDir, "refs", "replace")) || File.Exists(Path.Combine(CommonDir, "info", "grafts")))
            throw new NotSupportedException("Replace refs and grafted history are not supported.");
        ReadRefs(CommonDir);
        if (GitDir != CommonDir) ReadRefs(GitDir);
        if (Refs.Keys.Any(k => k.StartsWith("refs/replace/"))) throw new NotSupportedException("Replace refs are not supported.");
        var head = File.ReadAllText(Path.Combine(GitDir, "HEAD")).Trim();
        Refs["HEAD"] = head;
        HeadRef = head.StartsWith("ref: ") ? head.Substring(5) : null;
        Branches = Refs.Keys.Where(k => k.StartsWith("refs/heads/") || k.StartsWith("refs/remotes/"))
            .OrderBy(value => value, StringComparer.Ordinal).Select(k => ResolveRef(k) is { } id ? new Branch(k, ObjectId.Parse(id)) : null)
            .OfType<Branch>().ToList();
        AddObjectDirectory(Path.Combine(CommonDir, "objects"));
    }
    public string? GetConfig(string key) => config.TryGetValue(key, out var value) ? value : null;

    private static string FullPath(string path, string directory) => Path.GetFullPath(Path.Combine(directory, path));
    private static string RelativePath(string directory, string path)
    {
        var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), comparison)) return ".";
        // Both arguments are absolute paths. A trailing separator makes the base URI a directory.
        var root = new Uri(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar);
        return Uri.UnescapeDataString(root.MakeRelativeUri(new Uri(path)).ToString());
    }
    private void ReadConfig(string path)
    {
        if (!File.Exists(path)) return;
        string section = "";
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            var m = Regex.Match(line, "^\\[([^\\] \\t]+)(?:\\s+\"(.*)\")?\\]$");
            if (m.Success) { section = m.Groups[1].Value + (m.Groups[2].Success ? "." + m.Groups[2].Value : ""); continue; }
            int equal = line.IndexOf('=');
            if (equal >= 0) config[section + "." + line.Substring(0, equal).Trim()] = line.Substring(equal + 1).Trim().Trim('"');
        }
    }
    private void ReadRefs(string dir)
    {
        var packed = Path.Combine(dir, "packed-refs");
        if (File.Exists(packed)) foreach (var line in File.ReadLines(packed))
        {
            if (line.Length == 0 || line[0] is '#' or '^') continue;
            var parts = line.Split(new[] { ' ' }, 2);
            if (parts.Length == 2) Refs[parts[1]] = parts[0];
        }
        var refs = Path.Combine(dir, "refs");
        if (Directory.Exists(refs)) foreach (var file in Directory.EnumerateFiles(refs, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".lock")) continue;
            Refs[RelativePath(dir, file).Replace('\\', '/')] = File.ReadAllText(file).Trim();
        }
    }
    public string? ResolveRef(string name)
    {
        var visited = new HashSet<string>();
        while (Refs.TryGetValue(name, out var value))
        {
            if (!visited.Add(name)) throw new InvalidDataException("Cyclic symbolic reference.");
            if (!value.StartsWith("ref: ")) return value;
            name = value.Substring(5);
        }
        return null;
    }
    public ObjectId ResolveCommit(string revision)
    {
        var id = ResolveRef(revision) ?? ResolveRef("refs/heads/" + revision) ?? ResolveRef("refs/tags/" + revision)
            ?? ResolveRef("refs/remotes/" + revision);
        if (id == null && Regex.IsMatch(revision, "^[a-fA-F0-9]{4,40}$"))
        {
            var prefix = revision.ToLowerInvariant();
            if (prefix.Length == 40) id = prefix;
            else
            {
                var matches = new HashSet<string>();
                foreach (var dir in objectDirs)
                {
                    var subdir = Path.Combine(dir, prefix.Substring(0, 2));
                    if (Directory.Exists(subdir)) foreach (var file in Directory.EnumerateFiles(subdir))
                    {
                        var candidate = prefix.Substring(0, 2) + Path.GetFileName(file);
                        if (candidate.Length == 40 && candidate.StartsWith(prefix)) matches.Add(candidate);
                    }
                }
                foreach (var pack in packs) for (int i = 0; i < pack.Count; i++)
                {
                    var candidate = ObjectId.Read(pack.Bytes.AsSpan(1032 + i * 20)).ToString();
                    if (candidate.StartsWith(prefix)) matches.Add(candidate);
                }
                if (matches.Count != 1) throw new ArgumentException("Commit prefix is missing or ambiguous.");
                id = matches.Single();
            }
        }
        if (id == null) throw new ArgumentException($"Unknown revision: {revision}. Use a branch, tag or commit hash.");
        return PeelCommit(ObjectId.Parse(id));
    }
    public ObjectId PeelCommit(ObjectId id)
    {
        var seen = new HashSet<ObjectId>();
        while (seen.Add(id))
        {
            var obj = ReadObject(id);
            if (obj.Type == "commit") return id;
            if (obj.Type != "tag") throw new ArgumentException("Revision does not refer to a commit.");
            ObjectId? next = null;
            for (int pos = 0; next == null && NextHeader(obj.Data, ref pos, out int start, out int end);)
                if (HasPrefix(obj.Data, start, end, "object ")) next = HeaderId(obj.Data, start + 7, end);
            id = next ?? throw new InvalidDataException("Tag has no object.");
        }
        throw new InvalidDataException("Cyclic tag.");
    }
    public Branch? Upstream(Branch branch)
    {
        if (!branch.Ref.StartsWith("refs/heads/")) return null;
        var remote = GetConfig("branch." + branch.FriendlyName + ".remote");
        var merge = GetConfig("branch." + branch.FriendlyName + ".merge");
        if (remote == null || merge == null) return null;
        var reference = remote == "." ? merge : "refs/remotes/" + remote + "/" + merge.Substring("refs/heads/".Length);
        return Branches.FirstOrDefault(b => b.Ref == reference);
    }
    private void AddObjectDirectory(string directory)
    {
        directory = Path.GetFullPath(directory);
        if (objectDirs.Contains(directory)) return;
        objectDirs.Add(directory);
        var packDir = Path.Combine(directory, "pack");
        if (Directory.Exists(packDir)) foreach (var file in Directory.EnumerateFiles(packDir, "*.idx").OrderBy(value => value, StringComparer.Ordinal))
        {
            var bytes = File.ReadAllBytes(file);
            if (bytes.Length < 1032 || U32(bytes, 0) != 0xff744f63 || U32(bytes, 4) != 2)
                throw new NotSupportedException("Only version-2 Git pack indexes are supported.");
            int count = checked((int)U32(bytes, 1028));
            if (bytes.Length < 1032L + count * 28L + 40) throw new InvalidDataException("Truncated pack index.");
            packs.Add(new PackIndex(Path.ChangeExtension(file, ".pack"), bytes, count));
        }
        var alternates = Path.Combine(directory, "info", "alternates");
        if (File.Exists(alternates)) foreach (var line in File.ReadLines(alternates).Where(l => l.Length > 0))
        {
            if (line.StartsWith("\"", StringComparison.Ordinal)) throw new NotSupportedException("Quoted alternate object paths are not supported.");
            AddObjectDirectory(FullPath(line, directory));
        }
    }
    public GitObject ReadObject(string id) => ReadObject(ObjectId.Parse(id));
    public GitObject ReadObject(ObjectId id)
    {
        if (objects.TryGetValue(id, out var cached)) return cached;
        Span<byte> wanted = stackalloc byte[ObjectId.Size];
        id.CopyTo(wanted);
        // Loose objects are rare in a packed repository; only then is the hex path needed.
        string? hex = null;
        foreach (var dir in objectDirs)
        {
            hex ??= id.ToString();
            var file = Path.Combine(dir, hex.Substring(0, 2), hex.Substring(2));
            if (!File.Exists(file)) continue;
            using var input = File.OpenRead(file);
            var data = Inflate(input);
            int zero = Array.IndexOf(data, (byte)0);
            if (zero < 0) throw new InvalidDataException("Invalid loose object header.");
            var header = Encoding.ASCII.GetString(data, 0, zero).Split(' ');
            var body = new byte[data.Length - zero - 1];
            Buffer.BlockCopy(data, zero + 1, body, 0, body.Length);
            if (header.Length != 2 || long.Parse(header[1]) != body.Length) throw new InvalidDataException("Invalid loose object size.");
            return Remember(objects, id, new GitObject(header[0], body));
        }
        foreach (var pack in packs)
        {
            int low = wanted[0] == 0 ? 0 : checked((int)U32(pack.Bytes, 8 + (wanted[0] - 1) * 4));
            int high = checked((int)U32(pack.Bytes, 8 + wanted[0] * 4)) - 1;
            while (low <= high)
            {
                int mid = low + (high - low) / 2;
                int compare = 0;
                for (int i = 0; i < wanted.Length && compare == 0; i++)
                    compare = pack.Bytes[1032 + mid * 20 + i].CompareTo(wanted[i]);
                if (compare < 0) low = mid + 1;
                else if (compare > 0) high = mid - 1;
                else
                {
                    uint offset = U32(pack.Bytes, 1032 + pack.Count * 24 + mid * 4);
                    long position = (offset & 0x80000000) == 0 ? offset : checked((long)U64(pack.Bytes, checked(1032 + pack.Count * 28 + (int)(offset & 0x7fffffff) * 8)));
                    return Remember(objects, id, ReadPacked(pack.Pack, position, 0));
                }
            }
        }
        throw new FileNotFoundException($"Git object {id} is missing. Partial clones are not fetched automatically.");
    }
    // Object type codes in a pack entry header. 5 is reserved.
    private enum PackType { Commit = 1, Tree = 2, Blob = 3, Tag = 4, OffsetDelta = 6, RefDelta = 7 }
    private GitObject ReadPacked(string path, long offset, int depth)
    {
        if (depth > 256) throw new InvalidDataException("Excessive pack delta depth.");
        var key = (path, offset);
        if (packedObjects.TryGetValue(key, out var cached)) return cached;
        // The pack stream is shared: seek first, since reading a delta base below moves it.
        var input = PackStream(path);
        input.Position = offset;
        int b = Next(input), shift = 4;
        var type = (PackType)((b >> 4) & 7);
        long size = b & 15;
        while ((b & 128) != 0)
        {
            b = Next(input);
            if (shift > 56) throw new InvalidDataException("Invalid pack object size.");
            size |= (long)(b & 127) << shift;
            shift += 7;
        }
        long baseOffset = 0;
        ObjectId baseId = default;
        if (type == PackType.OffsetDelta)
        {
            b = Next(input); long distance = b & 127;
            while ((b & 128) != 0) { b = Next(input); distance = checked(((distance + 1) << 7) + (b & 127)); }
            baseOffset = offset - distance;
            if (baseOffset < 12 || baseOffset >= offset) throw new InvalidDataException("Invalid delta base offset.");
        }
        else if (type == PackType.RefDelta)
        {
            Span<byte> hash = stackalloc byte[ObjectId.Size];
            for (int i = 0; i < hash.Length; i++) hash[i] = (byte)Next(input);
            baseId = ObjectId.Read(hash);
        }
        var data = Inflate(input);
        if (data.LongLength != size) throw new InvalidDataException("Invalid packed object size.");
        GitObject result;
        if (type is PackType.OffsetDelta or PackType.RefDelta)
        {
            var basis = type == PackType.OffsetDelta ? ReadPacked(path, baseOffset, depth + 1) : ReadObject(baseId);
            result = new GitObject(basis.Type, ApplyDelta(basis.Data, data));
        }
        else result = new GitObject(type switch
        {
            PackType.Commit => "commit", PackType.Tree => "tree", PackType.Blob => "blob", PackType.Tag => "tag",
            _ => throw new InvalidDataException("Invalid pack object type.")
        }, data);
        return Remember(packedObjects, key, result);
    }
    // Commits are kept parsed by ReadCommit; caching their bytes too would hold every commit twice.
    private static GitObject Remember<TKey>(Dictionary<TKey, GitObject> cache, TKey key, GitObject obj) where TKey : notnull =>
        obj.Type == "commit" ? obj : cache[key] = obj;
    private FileStream PackStream(string path)
    {
        if (disposed) throw new ObjectDisposedException(nameof(GitRepository));
        if (!packStreams.TryGetValue(path, out var stream))
            packStreams[path] = stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.RandomAccess);
        return stream;
    }
    private bool disposed;
    public void Dispose()
    {
        disposed = true;
        foreach (var stream in packStreams.Values) stream.Dispose();
        packStreams.Clear();
    }
    private static byte[] ApplyDelta(byte[] basis, byte[] delta)
    {
        int p = 0;
        long Varint()
        {
            long n = 0; int shift = 0, b;
            do { if (p >= delta.Length || shift > 56) throw new InvalidDataException("Invalid delta integer."); b = delta[p++]; n |= (long)(b & 127) << shift; shift += 7; } while ((b & 128) != 0);
            return n;
        }
        if (Varint() != basis.LongLength) throw new InvalidDataException("Delta base size mismatch.");
        var result = new byte[checked((int)Varint())]; int output = 0;
        while (p < delta.Length)
        {
            int op = delta[p++];
            if ((op & 128) != 0)
            {
                int offset = 0, size = 0;
                for (int i = 0; i < 4; i++) if ((op & (1 << i)) != 0) offset |= delta[p++] << (8 * i);
                for (int i = 0; i < 3; i++) if ((op & (1 << (i + 4))) != 0) size |= delta[p++] << (8 * i);
                if (size == 0) size = 65536;
                if (offset < 0 || size > basis.Length - offset || size > result.Length - output) throw new InvalidDataException("Invalid delta copy.");
                Buffer.BlockCopy(basis, offset, result, output, size); output += size;
            }
            else
            {
                if (op == 0 || op > delta.Length - p || op > result.Length - output) throw new InvalidDataException("Invalid delta insert.");
                Buffer.BlockCopy(delta, p, result, output, op); p += op; output += op;
            }
        }
        if (output != result.Length) throw new InvalidDataException("Delta result size mismatch.");
        return result;
    }
    private static byte[] Inflate(Stream input)
    {
        // ZLibStream is available on .NET 9, but deliberately use this netstandard-compatible
        // path on all targets. Git uses zlib framing; consume the header before decompressing raw DEFLATE.
        int cmf = Next(input), flg = Next(input);
        if ((cmf & 15) != 8 || (cmf >> 4) > 7 || ((cmf << 8) + flg) % 31 != 0 || (flg & 32) != 0)
            throw new InvalidDataException("Invalid or unsupported zlib header.");
        using var z = new DeflateStream(input, CompressionMode.Decompress, leaveOpen: true);
        using var output = new MemoryStream();
        // Not CopyTo: it pumps the whole remaining source stream through the inflater, which
        // for a pack file means reading to its end for every object. Read stops at the end of
        // the compressed object.
        var buffer = new byte[16384];
        int read;
        while ((read = z.Read(buffer, 0, buffer.Length)) > 0) output.Write(buffer, 0, read);
        return output.ToArray();
    }
    private static int Next(Stream input) { int b = input.ReadByte(); return b < 0 ? throw new EndOfStreamException() : b; }
    private static uint U32(byte[] data, int offset) =>
        ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
    private static ulong U64(byte[] data, int offset) => ((ulong)U32(data, offset) << 32) | U32(data, offset + 4);
    // Finds the next header line of a commit or tag, stopping at the blank line before the message.
    private static bool NextHeader(byte[] data, ref int pos, out int start, out int end)
    {
        start = end = pos;
        if (pos >= data.Length || data[pos] == '\n') return false;
        int newline = Array.IndexOf(data, (byte)'\n', pos);
        end = newline < 0 ? data.Length : newline;
        pos = end + 1;
        return true;
    }
    private static bool HasPrefix(byte[] data, int start, int end, string prefix)
    {
        if (end - start < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++) if (data[start + i] != prefix[i]) return false;
        return true;
    }
    private static ObjectId HeaderId(byte[] data, int start, int end) =>
        ObjectId.TryParse(data.AsSpan(start, end - start), out var id) ? id : throw new InvalidDataException("Invalid object id in header.");
    public Commit ReadCommit(string id) => ReadCommit(ObjectId.Parse(id));
    public Commit ReadCommit(ObjectId id)
    {
        if (commits.TryGetValue(id, out var cached)) return cached;
        var obj = ReadObject(id);
        if (obj.Type != "commit") throw new InvalidDataException("Expected a commit object.");
        var data = obj.Data;
        ObjectId? tree = null;
        long? time = null;
        var parents = new List<ObjectId>(2);
        int pos = 0;
        while (NextHeader(data, ref pos, out int start, out int end))
        {
            if (HasPrefix(data, start, end, "tree ")) tree ??= HeaderId(data, start + 5, end);
            else if (HasPrefix(data, start, end, "parent ")) parents.Add(HeaderId(data, start + 7, end));
            else if (HasPrefix(data, start, end, "committer ") && time == null)
            {
                // "committer <name> <email> <seconds> <timezone>": the time is the second-to-last field.
                int zone = Array.LastIndexOf(data, (byte)' ', end - 1, end - start);
                int seconds = zone > start ? Array.LastIndexOf(data, (byte)' ', zone - 1, zone - start) : -1;
                if (seconds < start) throw new InvalidDataException("Invalid committer line.");
                time = long.Parse(Encoding.ASCII.GetString(data, seconds + 1, zone - seconds - 1));
            }
        }
        if (pos >= data.Length || tree == null || time == null) throw new InvalidDataException("Invalid commit.");
        // Only the subject line of the message is kept.
        int messageStart = pos + 1, messageEnd = Array.IndexOf(data, (byte)'\n', messageStart);
        if (messageEnd < 0) messageEnd = data.Length;
        var subject = Encoding.UTF8.GetString(data, messageStart, messageEnd - messageStart);
        return commits[id] = new Commit(id, tree.Value, parents.ToArray(), time.Value, subject);
    }
    private Dictionary<string, (string Mode, ObjectId Id)> ReadTree(ObjectId id)
    {
        if (trees.TryGetValue(id, out var cached)) return cached;
        var obj = ReadObject(id); if (obj.Type != "tree") throw new InvalidDataException("Expected tree.");
        var entries = new Dictionary<string, (string, ObjectId)>(StringComparer.Ordinal); int p = 0;
        while (p < obj.Data.Length)
        {
            int space = Array.IndexOf(obj.Data, (byte)' ', p), zero = Array.IndexOf(obj.Data, (byte)0, p);
            if (space < p || zero < space || zero + 21 > obj.Data.Length) throw new InvalidDataException("Invalid tree entry.");
            var mode = Encoding.ASCII.GetString(obj.Data, p, space - p);
            var name = Encoding.UTF8.GetString(obj.Data, space + 1, zero - space - 1);
            entries[name] = (mode, ObjectId.Read(obj.Data.AsSpan(zero + 1))); p = zero + 21;
        }
        return trees[id] = entries;
    }
    public string? ReadFile(ObjectId commit, string path)
    {
        var tree = ReadCommit(commit).Tree;
        var parts = path.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            if (!ReadTree(tree).TryGetValue(parts[i], out var entry)) return null;
            if (i == parts.Length - 1)
            {
                var obj = ReadObject(entry.Id);
                return obj.Type == "blob" ? Encoding.UTF8.GetString(obj.Data) : null;
            }
            if (entry.Mode != "40000" && entry.Mode != "040000") return null;
            tree = entry.Id;
        }
        return null;
    }
    /// <remarks>The result is cached and shared between callers: do not modify it.</remarks>
    public HashSet<ObjectId> Reachable(ObjectId? start, bool firstParent = false)
    {
        if (start is not { } from) return new HashSet<ObjectId>();
        if (reachable.TryGetValue((from, firstParent), out var cached)) return cached;
        var seen = new HashSet<ObjectId>();
        var todo = new Stack<ObjectId>(); todo.Push(from);
        while (todo.Count > 0)
        {
            var id = todo.Pop();
            if (!seen.Add(id)) continue;
            var parents = ReadCommit(id).Parents;
            foreach (var parent in firstParent ? parents.Take(1) : parents) todo.Push(parent);
        }
        return reachable[(from, firstParent)] = seen;
    }
    public int CountBetween(ObjectId? exclude, ObjectId? include, bool firstParent = false)
    {
        var hidden = Reachable(exclude);
        return Reachable(include, firstParent).Count(id => !hidden.Contains(id));
    }
    public IEnumerable<ObjectId> Walk(ObjectId start, bool firstParent = false, bool topological = false)
    {
        if (firstParent)
        {
            var id = start;
            while (true)
            {
                yield return id;
                var parents = ReadCommit(id).Parents;
                if (parents.Length == 0) yield break;
                id = parents[0];
            }
        }
        // libgit2 defaults to commit-time order. Topological walks additionally keep children before parents.
        var queue = new SortedSet<(long Time, ObjectId Id)>();
        // Only a topological walk needs the whole history up front, to count each commit's children.
        var children = new Dictionary<ObjectId, int>();
        // It is not taken from the Reachable cache: walks from many start commits would keep a copy each.
        if (topological)
        {
            children[start] = 0;
            var todo = new Stack<ObjectId>(); todo.Push(start);
            while (todo.Count > 0)
                foreach (var parent in ReadCommit(todo.Pop()).Parents)
                {
                    if (children.TryGetValue(parent, out var count)) children[parent] = count + 1;
                    else { children[parent] = 1; todo.Push(parent); }
                }
        }
        // Every other commit is an ancestor of the start, so the start is the only one without children.
        queue.Add((-ReadCommit(start).Time, start));
        var emitted = new HashSet<ObjectId>();
        while (queue.Count > 0)
        {
            var next = queue.Min;
            queue.Remove(next);
            var id = next.Id;
            if (!emitted.Add(id)) continue;
            yield return id;
            foreach (var parent in ReadCommit(id).Parents)
                if (!topological || --children[parent] == 0) queue.Add((-ReadCommit(parent).Time, parent));
        }
    }
}
}
