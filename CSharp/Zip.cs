// Zip.cs - ZIP / 7z / ISO archive reader and writer for .NET Framework 4.5+ (no NuGet, no third-party code).
// RAR is detected but cannot be read or written (see README.md).
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ArchiveLib
{
    public enum ArchiveFormat { Auto, Zip, SevenZip, Iso, Rar }
    public enum ZipEncryption { ZipCrypto, Aes128, Aes256 }

    /// <summary>Thrown when a password is required, or is wrong.</summary>
    public class ArchivePasswordException : Exception
    {
        public ArchivePasswordException(string msg) : base(msg) { }
    }

    public sealed class ArchiveEntry
    {
        /// <summary>Path inside the archive, always with '/' separators, no leading slash.</summary>
        public string Path;
        public long Size, PackedSize;
        public DateTime Modified;
        public bool IsDirectory, IsEncrypted;
        public uint Crc;
        /// <summary>"Deflate", "Store", "LZMA", "LZMA2:24 7zAES" ...</summary>
        public string Method;
        public int Index;
        internal object Tag;
        public string Name { get { int i = Path.TrimEnd('/').LastIndexOf('/'); return i < 0 ? Path.TrimEnd('/') : Path.Substring(i + 1).TrimEnd('/'); } }
        public override string ToString() { return Path; }
    }

    public sealed class ArchiveProgressEventArgs : EventArgs
    {
        public string Entry; public long Done, Total;
        /// <summary>Set to true in the handler to abort (OperationCanceledException is thrown).</summary>
        public bool Cancel;
    }

    // ---------------------------------------------------------------- utilities
    internal static class Crc32
    {
        static readonly uint[] T = Make();
        static uint[] Make() { uint[] t = new uint[256]; for (uint i = 0; i < 256; i++) { uint c = i; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[i] = c; } return t; }
        public static uint Update(uint crc, byte[] b, int o, int n) { crc = ~crc; for (int i = 0; i < n; i++) crc = T[(crc ^ b[o + i]) & 0xFF] ^ (crc >> 8); return ~crc; }
        public static uint Step(uint raw, byte b) { return T[(raw ^ b) & 0xFF] ^ (raw >> 8); }
    }

    internal static class ArcUtil
    {
        public static bool Wild(string pat, string text)
        {
            int p = 0, t = 0, star = -1, mark = 0; pat = pat.ToLowerInvariant(); text = text.ToLowerInvariant();
            while (t < text.Length)
            {
                if (p < pat.Length && (pat[p] == '?' || pat[p] == text[t])) { p++; t++; }
                else if (p < pat.Length && pat[p] == '*') { star = p++; mark = t; }
                else if (star >= 0) { p = star + 1; t = ++mark; }
                else return false;
            }
            while (p < pat.Length && pat[p] == '*') p++;
            return p == pat.Length;
        }

        /// <summary>Patterns without '/' match the file name only; patterns with '/' match the whole path. Case-insensitive, * and ?.</summary>
        public static bool Matches(List<string> pats, string path)
        {
            if (pats == null || pats.Count == 0) return false;
            string name = path.TrimEnd('/'); int i = name.LastIndexOf('/'); string file = i < 0 ? name : name.Substring(i + 1);
            foreach (string p0 in pats)
            {
                string p = p0.Replace('\\', '/').TrimStart('/');
                if (p.IndexOf('/') >= 0 ? Wild(p, name) : Wild(p, file)) return true;
            }
            return false;
        }

        public static string SafeJoin(string dir, string entryPath)
        {
            string rel = entryPath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            string full = Path.GetFullPath(Path.Combine(dir, rel)); string root = Path.GetFullPath(dir);
            if (!root.EndsWith(Path.DirectorySeparatorChar.ToString())) root += Path.DirectorySeparatorChar;
            if (!(full + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsafe path in archive: " + entryPath);
            return full;
        }

        public static string NormalizePath(string p) { p = p.Replace('\\', '/'); while (p.StartsWith("/")) p = p.Substring(1); while (p.StartsWith("./")) p = p.Substring(2); return p; }

        public static DateTime FromDos(int date, int time)
        {
            try { return new DateTime(1980 + (date >> 9), Math.Max(1, (date >> 5) & 15), Math.Max(1, date & 31), (time >> 11) & 31, (time >> 5) & 63, Math.Min(59, (time & 31) * 2)); }
            catch { return new DateTime(1980, 1, 1); }
        }
        public static void ToDos(DateTime d, out int date, out int time)
        {
            if (d.Year < 1980) d = new DateTime(1980, 1, 1); if (d.Year > 2107) d = new DateTime(2107, 12, 31);
            date = ((d.Year - 1980) << 9) | (d.Month << 5) | d.Day; time = (d.Hour << 11) | (d.Minute << 5) | (d.Second / 2);
        }

        public static void ReadFully(Stream s, byte[] b, int o, int n)
        {
            while (n > 0) { int r = s.Read(b, o, n); if (r <= 0) throw new EndOfStreamException("Unexpected end of archive."); o += r; n -= r; }
        }
        public static byte[] ReadBytes(Stream s, int n) { byte[] b = new byte[n]; ReadFully(s, b, 0, n); return b; }
    }

    /// <summary>Read-only window over a shared seekable stream (thread-safe through the shared lock).</summary>
    internal sealed class ArcSubStream : Stream
    {
        readonly Stream s; readonly object lk; readonly long start, len; long pos;
        public ArcSubStream(Stream baseStream, object sharedLock, long offset, long length) { s = baseStream; lk = sharedLock; start = offset; len = length; }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { return len; } } public override long Position { get { return pos; } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c)
        {
            long left = len - pos; if (left <= 0) return 0; if (c > left) c = (int)left;
            lock (lk) { s.Position = start + pos; int n = s.Read(b, o, c); pos += n; return n; }
        }
        public override long Seek(long o, SeekOrigin so) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    /// <summary>Write-only pass-through that counts bytes (works on non-seekable outputs).</summary>
    internal sealed class ArcCountStream : Stream
    {
        readonly Stream s; long n;
        public ArcCountStream(Stream inner) { s = inner; }
        public override bool CanRead { get { return false; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return true; } }
        public override long Length { get { return n; } } public override long Position { get { return n; } set { throw new NotSupportedException(); } }
        public override void Flush() { s.Flush(); }
        public override int Read(byte[] b, int o, int c) { throw new NotSupportedException(); }
        public override long Seek(long o, SeekOrigin so) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { s.Write(b, o, c); n += c; }
    }

    // ---------------------------------------------------------------- reader base
    public abstract class ArchiveReader : IDisposable
    {
        protected readonly List<ArchiveEntry> list = new List<ArchiveEntry>();
        public ArchiveFormat Format { get; protected set; }
        /// <summary>Password used to decrypt entries (and, for 7z, the encrypted file list).</summary>
        public string Password { get; set; }
        public IList<ArchiveEntry> Entries { get { return list.AsReadOnly(); } }
        public event EventHandler<ArchiveProgressEventArgs> Progress;

        protected void Report(string name, long done, long total)
        {
            EventHandler<ArchiveProgressEventArgs> h = Progress; if (h == null) return;
            ArchiveProgressEventArgs a = new ArchiveProgressEventArgs(); a.Entry = name; a.Done = done; a.Total = total; h(this, a);
            if (a.Cancel) throw new OperationCanceledException();
        }

        public abstract void Extract(ArchiveEntry entry, Stream destination);
        public abstract void Dispose();

        public ArchiveEntry Find(string path)
        {
            path = ArcUtil.NormalizePath(path);
            foreach (ArchiveEntry e in list) if (string.Equals(e.Path.TrimEnd('/'), path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return e;
            return null;
        }

        public byte[] ReadAllBytes(ArchiveEntry entry) { MemoryStream ms = new MemoryStream(); Extract(entry, ms); return ms.ToArray(); }
        public string ReadAllText(ArchiveEntry entry) { return Encoding.UTF8.GetString(ReadAllBytes(entry)); }
        public virtual Stream OpenRead(ArchiveEntry entry) { MemoryStream ms = new MemoryStream(); Extract(entry, ms); ms.Position = 0; return ms; }

        /// <summary>Extracts one entry below <paramref name="directory"/> (paths are checked against "../" tricks). Returns the full path.</summary>
        public string ExtractTo(ArchiveEntry entry, string directory)
        {
            string full = ArcUtil.SafeJoin(directory, entry.Path);
            if (entry.IsDirectory) { Directory.CreateDirectory(full); return full; }
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            try { using (FileStream fs = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None)) Extract(entry, fs); }
            catch { try { File.Delete(full); } catch { } throw; }
            try { if (entry.Modified.Year > 1980) File.SetLastWriteTime(full, entry.Modified); } catch { }
            return full;
        }

        public virtual void ExtractAll(string directory)
        {
            Directory.CreateDirectory(directory);
            foreach (ArchiveEntry e in list) ExtractTo(e, directory);
        }
    }

    public static class Archive
    {
        public static ArchiveFormat Detect(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) return Detect(fs);
        }
        public static ArchiveFormat Detect(Stream s)
        {
            byte[] h = new byte[8]; s.Position = 0; int n = s.Read(h, 0, 8);
            if (n >= 4 && h[0] == 'P' && h[1] == 'K' && (h[2] == 3 || h[2] == 5)) return ArchiveFormat.Zip;
            if (n >= 6 && h[0] == 0x37 && h[1] == 0x7A && h[2] == 0xBC && h[3] == 0xAF && h[4] == 0x27 && h[5] == 0x1C) return ArchiveFormat.SevenZip;
            if (n >= 6 && h[0] == 'R' && h[1] == 'a' && h[2] == 'r' && h[3] == '!' && h[4] == 0x1A && h[5] == 7) return ArchiveFormat.Rar;
            if (s.Length > 0x8006) { byte[] c = new byte[5]; s.Position = 0x8001; s.Read(c, 0, 5); if (c[0] == 'C' && c[1] == 'D' && c[2] == '0' && c[3] == '0' && c[4] == '1') return ArchiveFormat.Iso; }
            return ArchiveFormat.Auto;
        }

        public static ArchiveReader Open(string path) { return Open(path, null); }
        public static ArchiveReader Open(string path, string password)
        {
            FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.RandomAccess);
            try { return Open(fs, password, true); } catch { fs.Dispose(); throw; }
        }
        /// <summary>Opens from a seekable stream. The reader owns the stream when ownsStream is true.</summary>
        public static ArchiveReader Open(Stream stream, string password, bool ownsStream)
        {
            ArchiveFormat f = Detect(stream); ArchiveReader r;
            switch (f)
            {
                case ArchiveFormat.Zip: r = new ZipArchiveReader(stream, ownsStream, password); break;
                case ArchiveFormat.SevenZip: r = new SevenZipArchiveReader(stream, ownsStream, password); break;
                case ArchiveFormat.Iso: r = new IsoArchiveReader(stream, ownsStream); break;
                case ArchiveFormat.Rar: throw new NotSupportedException("RAR archives are not supported (the RAR format is proprietary).");
                default: throw new InvalidDataException("Unknown archive format.");
            }
            r.Password = password; return r;
        }

        public static void ExtractAll(string archivePath, string directory) { ExtractAll(archivePath, directory, null); }
        public static void ExtractAll(string archivePath, string directory, string password)
        {
            using (ArchiveReader r = Open(archivePath, password)) r.ExtractAll(directory);
        }

        /// <summary>Format from file extension: .zip .epub .docx ... = Zip, .7z = SevenZip, .iso = Iso.</summary>
        public static ArchiveFormat FormatFromExtension(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant()) { case ".7z": return ArchiveFormat.SevenZip; case ".iso": return ArchiveFormat.Iso; default: return ArchiveFormat.Zip; }
        }
    }

    // ---------------------------------------------------------------- writer
    public sealed class ArchiveWriter
    {
        internal sealed class Item { public string Name; public bool Dir; public long Size; public DateTime Mod; public Func<Stream> Open; }
        internal readonly List<Item> Items = new List<Item>();

        /// <summary>Output format: Zip, SevenZip or Iso.</summary>
        public ArchiveFormat Format = ArchiveFormat.Zip;
        /// <summary>Enables encryption (Zip and 7z).</summary>
        public string Password;
        /// <summary>7z only: also encrypt the file list (names, sizes, dates). ZIP cannot hide names - an exception is thrown.</summary>
        public bool EncryptFileNames;
        public ZipEncryption ZipEncryption = ZipEncryption.Aes256;
        /// <summary>0 = store, 1-9 = increasing effort.</summary>
        public int Level = 5;
        /// <summary>Entries matching these patterns are written without encryption (e.g. "mimetype", "*.xml", "META-INF/container.xml").</summary>
        public readonly List<string> NoEncryptPatterns = new List<string>();
        /// <summary>Entries matching these patterns are stored without compression (e.g. "mimetype", "*.png").</summary>
        public readonly List<string> NoCompressPatterns = new List<string>();
        /// <summary>7z: maximum size of one solid block that is compressed in memory.</summary>
        public long SolidBlockSize = 32L * 1024 * 1024;
        public string VolumeLabel = "CDROM";
        /// <summary>ISO: also write a Joliet tree (long Unicode names, needed by Windows for real file names).</summary>
        public bool Joliet = true;
        public event EventHandler<ArchiveProgressEventArgs> Progress;

        public ArchiveWriter() { }
        public ArchiveWriter(ArchiveFormat format) { Format = format; }

        public void ExcludeFromEncryption(params string[] patterns) { NoEncryptPatterns.AddRange(patterns); }
        public void StoreWithoutCompression(params string[] patterns) { NoCompressPatterns.AddRange(patterns); }
        public int Count { get { return Items.Count; } }

        public void AddFile(string filePath) { AddFile(filePath, Path.GetFileName(filePath)); }
        public void AddFile(string filePath, string entryName)
        {
            FileInfo fi = new FileInfo(filePath); if (!fi.Exists) throw new FileNotFoundException(filePath);
            Item it = new Item(); it.Name = ArcUtil.NormalizePath(entryName); it.Size = fi.Length; it.Mod = fi.LastWriteTime;
            string p = filePath; it.Open = delegate() { return new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan); };
            Items.Add(it);
        }
        public void AddBytes(string entryName, byte[] data) { AddBytes(entryName, data, DateTime.Now); }
        public void AddBytes(string entryName, byte[] data, DateTime modified)
        {
            Item it = new Item(); it.Name = ArcUtil.NormalizePath(entryName); it.Size = data.Length; it.Mod = modified; byte[] d = data;
            it.Open = delegate() { return new MemoryStream(d, false); }; Items.Add(it);
        }
        public void AddText(string entryName, string text) { AddBytes(entryName, new UTF8Encoding(false).GetBytes(text)); }
        /// <summary>Adds a stream of known length; the opener is called each time the data is needed (once or twice).</summary>
        public void AddStream(string entryName, long length, Func<Stream> opener, DateTime modified)
        {
            Item it = new Item(); it.Name = ArcUtil.NormalizePath(entryName); it.Size = length; it.Mod = modified; it.Open = opener; Items.Add(it);
        }
        public void AddEmptyDirectory(string entryName)
        {
            Item it = new Item(); it.Name = ArcUtil.NormalizePath(entryName).TrimEnd('/') + "/"; it.Dir = true; it.Mod = DateTime.Now; Items.Add(it);
        }
        /// <summary>Adds a folder tree. prefix = folder name inside the archive (null/"" = directly at the root).</summary>
        public void AddDirectory(string directory, string prefix) { AddDirectory(directory, prefix, true); }
        public void AddDirectory(string directory, string prefix, bool recursive)
        {
            DirectoryInfo di = new DirectoryInfo(directory); string pre = string.IsNullOrEmpty(prefix) ? "" : ArcUtil.NormalizePath(prefix).TrimEnd('/') + "/";
            if (pre.Length > 0) AddEmptyDirectory(pre);
            AddDirRec(di, pre, recursive);
        }
        void AddDirRec(DirectoryInfo di, string pre, bool rec)
        {
            foreach (FileInfo f in di.GetFiles()) AddFile(f.FullName, pre + f.Name);
            if (!rec) return;
            foreach (DirectoryInfo d in di.GetDirectories())
            {
                string n = pre + d.Name + "/"; bool any = d.GetFileSystemInfos().Length > 0;
                if (!any) AddEmptyDirectory(n); AddDirRec(d, n, true);
            }
        }

        internal bool Report(string name, long done, long total)
        {
            EventHandler<ArchiveProgressEventArgs> h = Progress; if (h == null) return true;
            ArchiveProgressEventArgs a = new ArchiveProgressEventArgs(); a.Entry = name; a.Done = done; a.Total = total; h(this, a);
            if (a.Cancel) throw new OperationCanceledException(); return true;
        }
        internal bool Encrypts(Item it) { return Password != null && Password.Length > 0 && !it.Dir && !ArcUtil.Matches(NoEncryptPatterns, it.Name); }
        internal long TotalBytes() { long t = 0; foreach (Item i in Items) t += i.Size; return t; }

        public void Save(string path)
        {
            string tmp = path; FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536);
            bool ok = false;
            try { Save(fs); fs.Flush(); ok = true; }
            finally { fs.Dispose(); if (!ok) { try { File.Delete(tmp); } catch { } } }
        }

        /// <summary>Writes the archive. 7z and ISO need a seekable stream.</summary>
        public void Save(Stream output)
        {
            if (Format == ArchiveFormat.Auto) Format = ArchiveFormat.Zip;
            if (Format == ArchiveFormat.Rar) throw new NotSupportedException("RAR archives cannot be created (proprietary format).");
            if (EncryptFileNames && (Password == null || Password.Length == 0)) throw new InvalidOperationException("EncryptFileNames needs a Password.");
            switch (Format)
            {
                case ArchiveFormat.Zip:
                    if (EncryptFileNames) throw new NotSupportedException("The ZIP format cannot encrypt file names (no common tool supports it). Use 7z for that.");
                    new ZipArchiveWriter(this).Write(output); break;
                case ArchiveFormat.SevenZip: new SevenZipArchiveWriter(this).Write(output); break;
                case ArchiveFormat.Iso:
                    if (Password != null && Password.Length > 0) throw new NotSupportedException("ISO images cannot be encrypted.");
                    new IsoArchiveWriter(this).Write(output); break;
            }
        }
    }

    // ================================================================ ZIP
    internal static class ZipAes
    {
        public static byte[] Pbkdf2(byte[] pwd, byte[] salt, int iter, int len)
        {
            using (HMACSHA1 h = new HMACSHA1(pwd))
            {
                byte[] r = new byte[len]; int pos = 0;
                for (int blk = 1; pos < len; blk++)
                {
                    byte[] s = new byte[salt.Length + 4]; Buffer.BlockCopy(salt, 0, s, 0, salt.Length);
                    s[salt.Length] = (byte)(blk >> 24); s[salt.Length + 1] = (byte)(blk >> 16); s[salt.Length + 2] = (byte)(blk >> 8); s[salt.Length + 3] = (byte)blk;
                    byte[] u = h.ComputeHash(s); byte[] t = (byte[])u.Clone();
                    for (int i = 1; i < iter; i++) { u = h.ComputeHash(u); for (int k = 0; k < t.Length; k++) t[k] ^= u[k]; }
                    int n = Math.Min(t.Length, len - pos); Buffer.BlockCopy(t, 0, r, pos, n); pos += n;
                }
                return r;
            }
        }
        public static int KeyLen(int strength) { return strength == 1 ? 16 : strength == 2 ? 24 : 32; }
        public static void Derive(string password, byte[] salt, int strength, out byte[] encKey, out byte[] authKey, out byte[] verifier)
        {
            int kl = KeyLen(strength); byte[] dk = Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 1000, 2 * kl + 2);
            encKey = new byte[kl]; authKey = new byte[kl]; verifier = new byte[2];
            Buffer.BlockCopy(dk, 0, encKey, 0, kl); Buffer.BlockCopy(dk, kl, authKey, 0, kl); verifier[0] = dk[2 * kl]; verifier[1] = dk[2 * kl + 1];
        }
    }

    /// <summary>AES in CTR mode with the little-endian counter used by WinZip.</summary>
    internal sealed class AesCtr : IDisposable
    {
        readonly Aes aes; readonly ICryptoTransform enc; ulong counter = 1; readonly byte[] ks = new byte[4096]; int ksPos = 4096;
        public AesCtr(byte[] key) { aes = Aes.Create(); aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None; aes.Key = key; enc = aes.CreateEncryptor(); }
        public void Transform(byte[] b, int o, int n)
        {
            for (int i = 0; i < n; i++)
            {
                if (ksPos == ks.Length)
                {
                    byte[] ctr = new byte[ks.Length];
                    for (int blk = 0; blk < ks.Length / 16; blk++) { ulong c = counter++; for (int k = 0; k < 8; k++) ctr[blk * 16 + k] = (byte)(c >> (8 * k)); }
                    enc.TransformBlock(ctr, 0, ctr.Length, ks, 0); ksPos = 0;
                }
                b[o + i] ^= ks[ksPos++];
            }
        }
        public void Dispose() { enc.Dispose(); ((IDisposable)aes).Dispose(); }
    }

    internal sealed class ZipCryptoKeys
    {
        uint k0 = 0x12345678, k1 = 0x23456789, k2 = 0x34567890;
        public ZipCryptoKeys(string password) { foreach (byte b in Encoding.UTF8.GetBytes(password)) Upd(b); }
        void Upd(byte b) { k0 = Crc32.Step(k0, b); k1 = (k1 + (k0 & 0xFF)) * 134775813u + 1; k2 = Crc32.Step(k2, (byte)(k1 >> 24)); }
        byte Next() { uint t = (k2 | 2); return (byte)((t * (t ^ 1)) >> 8); }
        public byte Decrypt(byte c) { byte p = (byte)(c ^ Next()); Upd(p); return p; }
        public byte Encrypt(byte p) { byte c = (byte)(p ^ Next()); Upd(p); return c; }
    }

    internal sealed class ZipCryptoReadStream : Stream
    {
        readonly Stream s; readonly ZipCryptoKeys k; long left;
        public ZipCryptoReadStream(Stream raw, string password, byte check)
        {
            s = raw; k = new ZipCryptoKeys(password); byte[] h = ArcUtil.ReadBytes(raw, 12); byte last = 0; for (int i = 0; i < 12; i++) last = k.Decrypt(h[i]);
            if (last != check) throw new ArchivePasswordException("Wrong password."); left = raw.Length - 12;
        }
        public override int Read(byte[] b, int o, int c) { if (left <= 0) return 0; if (c > left) c = (int)left; int n = s.Read(b, o, c); for (int i = 0; i < n; i++) b[o + i] = k.Decrypt(b[o + i]); left -= n; return n; }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { } public override long Seek(long o, SeekOrigin so) { throw new NotSupportedException(); } public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    internal sealed class ZipAesReadStream : Stream
    {
        readonly Stream s; readonly AesCtr ctr; readonly HMACSHA1 mac; long left; bool verified;
        public ZipAesReadStream(Stream raw, int strength, string password)
        {
            s = raw; int saltLen = ZipAes.KeyLen(strength) / 2; byte[] salt = ArcUtil.ReadBytes(raw, saltLen), pv = ArcUtil.ReadBytes(raw, 2);
            byte[] ek, ak, ver; ZipAes.Derive(password, salt, strength, out ek, out ak, out ver);
            if (ver[0] != pv[0] || ver[1] != pv[1]) throw new ArchivePasswordException("Wrong password.");
            ctr = new AesCtr(ek); mac = new HMACSHA1(ak); left = raw.Length - saltLen - 2 - 10;
            if (left < 0) throw new InvalidDataException("Truncated AES entry.");
        }
        public override int Read(byte[] b, int o, int c)
        {
            if (left <= 0) { Verify(); return 0; }
            if (c > left) c = (int)left; int n = s.Read(b, o, c); if (n <= 0) return 0;
            mac.TransformBlock(b, o, n, null, 0); ctr.Transform(b, o, n); left -= n; return n;
        }
        /// <summary>Reads any unread ciphertext and checks the 10-byte authentication code.</summary>
        public void Verify()
        {
            if (verified) return; byte[] tmp = new byte[4096];
            while (left > 0) { int n = s.Read(tmp, 0, (int)Math.Min(left, tmp.Length)); if (n <= 0) break; mac.TransformBlock(tmp, 0, n, null, 0); left -= n; }
            mac.TransformFinalBlock(new byte[0], 0, 0); byte[] auth = ArcUtil.ReadBytes(s, 10); verified = true;
            for (int i = 0; i < 10; i++) if (auth[i] != mac.Hash[i]) throw new ArchivePasswordException("AES authentication failed (wrong password or corrupt data).");
        }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { } public override long Seek(long o, SeekOrigin so) { throw new NotSupportedException(); } public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    internal sealed class ZipInfo { public int Method, Flags, ActualMethod, AesStrength, AesVersion, ModTime; public long Offset, CSize; }

    internal sealed class ZipArchiveReader : ArchiveReader
    {
        readonly Stream s; readonly bool owns; readonly object lk = new object();
        static string Cp437(byte[] b) { return Encoding.GetEncoding(437).GetString(b); }

        public ZipArchiveReader(Stream stream, bool ownsStream, string password)
        {
            s = stream; owns = ownsStream; Format = ArchiveFormat.Zip; Password = password;
            long len = s.Length; int tail = (int)Math.Min(len, 65557 + 22); byte[] t = new byte[tail]; s.Position = len - tail; ArcUtil.ReadFully(s, t, 0, tail);
            int ep = -1; for (int i = tail - 22; i >= 0; i--) if (t[i] == 0x50 && t[i + 1] == 0x4B && t[i + 2] == 5 && t[i + 3] == 6) { ep = i; break; }
            if (ep < 0) throw new InvalidDataException("ZIP end-of-central-directory not found.");
            long total = BitConverter.ToUInt16(t, ep + 10), cdSize = BitConverter.ToUInt32(t, ep + 12), cdOff = BitConverter.ToUInt32(t, ep + 16);
            long eocdAbs = len - tail + ep;
            if ((total == 0xFFFF || cdSize == 0xFFFFFFFFL || cdOff == 0xFFFFFFFFL) && eocdAbs >= 20)
            {
                byte[] loc = new byte[20]; s.Position = eocdAbs - 20; ArcUtil.ReadFully(s, loc, 0, 20);
                if (BitConverter.ToUInt32(loc, 0) == 0x07064b50)
                {
                    byte[] z = new byte[56]; s.Position = BitConverter.ToInt64(loc, 8); ArcUtil.ReadFully(s, z, 0, 56);
                    if (BitConverter.ToUInt32(z, 0) == 0x06064b50) { total = BitConverter.ToInt64(z, 32); cdSize = BitConverter.ToInt64(z, 40); cdOff = BitConverter.ToInt64(z, 48); }
                }
            }
            byte[] cd = new byte[cdSize]; s.Position = cdOff; ArcUtil.ReadFully(s, cd, 0, cd.Length);
            int p = 0;
            while (p + 46 <= cd.Length && BitConverter.ToUInt32(cd, p) == 0x02014b50)
            {
                ZipInfo zi = new ZipInfo(); int flags = BitConverter.ToUInt16(cd, p + 8); zi.Flags = flags; zi.Method = BitConverter.ToUInt16(cd, p + 10);
                zi.ModTime = BitConverter.ToUInt16(cd, p + 12); int dt = BitConverter.ToUInt16(cd, p + 14);
                uint crc = BitConverter.ToUInt32(cd, p + 16); long cs = BitConverter.ToUInt32(cd, p + 20), us = BitConverter.ToUInt32(cd, p + 24);
                int nl = BitConverter.ToUInt16(cd, p + 28), el = BitConverter.ToUInt16(cd, p + 30), cl = BitConverter.ToUInt16(cd, p + 32); long off = BitConverter.ToUInt32(cd, p + 42);
                byte[] nb = new byte[nl]; Buffer.BlockCopy(cd, p + 46, nb, 0, nl); string name = (flags & 0x800) != 0 ? Encoding.UTF8.GetString(nb) : Cp437(nb);
                int ex = p + 46 + nl, exEnd = ex + el;
                while (ex + 4 <= exEnd)
                {
                    int id = BitConverter.ToUInt16(cd, ex), sz = BitConverter.ToUInt16(cd, ex + 2), q = ex + 4;
                    if (id == 1) { if (us == 0xFFFFFFFFL && q + 8 <= ex + 4 + sz) { us = BitConverter.ToInt64(cd, q); q += 8; } if (cs == 0xFFFFFFFFL && q + 8 <= ex + 4 + sz) { cs = BitConverter.ToInt64(cd, q); q += 8; } if (off == 0xFFFFFFFFL && q + 8 <= ex + 4 + sz) { off = BitConverter.ToInt64(cd, q); } }
                    else if (id == 0x9901 && sz >= 7) { zi.AesVersion = BitConverter.ToUInt16(cd, q); zi.AesStrength = cd[q + 4]; zi.ActualMethod = BitConverter.ToUInt16(cd, q + 5); }
                    else if (id == 0x7075 && sz > 5 && cd[q] == 1) name = Encoding.UTF8.GetString(cd, q + 5, sz - 5);
                    ex += 4 + sz;
                }
                zi.Offset = off; zi.CSize = cs; if (zi.Method != 99) zi.ActualMethod = zi.Method;
                ArchiveEntry e = new ArchiveEntry(); e.Path = ArcUtil.NormalizePath(name); e.Size = us; e.PackedSize = cs; e.Crc = crc; e.Index = list.Count; e.Tag = zi;
                e.IsDirectory = e.Path.EndsWith("/"); e.IsEncrypted = (flags & 1) != 0; e.Modified = ArcUtil.FromDos(dt, zi.ModTime);
                e.Method = (zi.ActualMethod == 0 ? "Store" : zi.ActualMethod == 8 ? "Deflate" : zi.ActualMethod == 9 ? "Deflate64" : zi.ActualMethod == 12 ? "BZip2" : zi.ActualMethod == 14 ? "LZMA" : "Method" + zi.ActualMethod)
                    + (e.IsEncrypted ? (zi.Method == 99 ? " AES-" + (ZipAes.KeyLen(zi.AesStrength) * 8) : " ZipCrypto") : "");
                list.Add(e); p += 46 + nl + el + cl;
            }
        }

        public override void Extract(ArchiveEntry e, Stream dest)
        {
            if (e.IsDirectory) return; ZipInfo zi = (ZipInfo)e.Tag;
            byte[] lh = new byte[30]; lock (lk) { s.Position = zi.Offset; ArcUtil.ReadFully(s, lh, 0, 30); }
            if (BitConverter.ToUInt32(lh, 0) != 0x04034b50) throw new InvalidDataException("Bad local header for " + e.Path);
            long dataStart = zi.Offset + 30 + BitConverter.ToUInt16(lh, 26) + BitConverter.ToUInt16(lh, 28);
            Stream raw = new ArcSubStream(s, lk, dataStart, zi.CSize); Stream src = raw; ZipAesReadStream aes = null;
            if (e.IsEncrypted)
            {
                if (string.IsNullOrEmpty(Password)) throw new ArchivePasswordException("A password is required for " + e.Path);
                if (zi.Method == 99) { aes = new ZipAesReadStream(raw, zi.AesStrength, Password); src = aes; }
                else src = new ZipCryptoReadStream(raw, Password, (zi.Flags & 8) != 0 ? (byte)(zi.ModTime >> 8) : (byte)(e.Crc >> 24));
            }
            Stream data;
            if (zi.ActualMethod == 0) data = src;
            else if (zi.ActualMethod == 8) data = new DeflateStream(src, CompressionMode.Decompress, true);
            else throw new NotSupportedException("ZIP compression method " + zi.ActualMethod + " is not supported.");
            uint crc = 0; long done = 0; byte[] buf = new byte[81920];
            try
            {
                int n; while ((n = data.Read(buf, 0, buf.Length)) > 0) { crc = Crc32.Update(crc, buf, 0, n); dest.Write(buf, 0, n); done += n; Report(e.Path, done, e.Size); }
                if (aes != null) aes.Verify();
            }
            catch (InvalidDataException) { if (e.IsEncrypted) throw new ArchivePasswordException("Wrong password or corrupt data in " + e.Path); throw; }
            if (done != e.Size) throw new InvalidDataException("Size mismatch in " + e.Path);
            bool aeNoCrc = zi.Method == 99 && zi.AesVersion == 2;
            if (!aeNoCrc && crc != e.Crc) { if (e.IsEncrypted) throw new ArchivePasswordException("Wrong password (CRC mismatch) in " + e.Path); throw new InvalidDataException("CRC mismatch in " + e.Path); }
        }

        public override void Dispose() { if (owns) s.Dispose(); }
    }

    internal sealed class ZipArchiveWriter
    {
        readonly ArchiveWriter w;
        sealed class Cd { public string Name; public byte[] NameBytes; public int Flags, Method, Time, Date, Aes, ActualMethod; public uint Crc; public long CSize, USize, Offset; public bool Dir, Zip64; }
        public ZipArchiveWriter(ArchiveWriter writer) { w = writer; }

        static void W16(Stream s, int v) { s.WriteByte((byte)v); s.WriteByte((byte)(v >> 8)); }
        static void W32(Stream s, uint v) { W16(s, (int)(v & 0xFFFF)); W16(s, (int)(v >> 16)); }
        static void W64(Stream s, long v) { W32(s, (uint)(v & 0xFFFFFFFFL)); W32(s, (uint)(v >> 32)); }

        sealed class AesWriteStream : Stream
        {
            readonly Stream o; readonly AesCtr ctr; readonly HMACSHA1 mac; bool done;
            public AesWriteStream(Stream output, int strength, string pwd)
            {
                o = output; byte[] salt = new byte[ZipAes.KeyLen(strength) / 2]; using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
                byte[] ek, ak, ver; ZipAes.Derive(pwd, salt, strength, out ek, out ak, out ver); ctr = new AesCtr(ek); mac = new HMACSHA1(ak);
                o.Write(salt, 0, salt.Length); o.Write(ver, 0, 2);
            }
            public override void Write(byte[] b, int off, int c) { byte[] t = new byte[c]; Buffer.BlockCopy(b, off, t, 0, c); ctr.Transform(t, 0, c); mac.TransformBlock(t, 0, c, null, 0); o.Write(t, 0, c); }
            public void Finish() { if (done) return; done = true; mac.TransformFinalBlock(new byte[0], 0, 0); o.Write(mac.Hash, 0, 10); }
            public override bool CanRead { get { return false; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return true; } }
            public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { } public override int Read(byte[] b, int o2, int c) { throw new NotSupportedException(); }
            public override long Seek(long o2, SeekOrigin so) { throw new NotSupportedException(); } public override void SetLength(long v) { throw new NotSupportedException(); }
        }

        sealed class CryptoWriteStream : Stream
        {
            readonly Stream o; readonly ZipCryptoKeys k;
            public CryptoWriteStream(Stream output, string pwd, byte check)
            {
                o = output; k = new ZipCryptoKeys(pwd); byte[] h = new byte[12]; using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(h);
                h[11] = check; for (int i = 0; i < 12; i++) h[i] = k.Encrypt(h[i]); o.Write(h, 0, 12);
            }
            public override void Write(byte[] b, int off, int c) { byte[] t = new byte[c]; for (int i = 0; i < c; i++) t[i] = k.Encrypt(b[off + i]); o.Write(t, 0, c); }
            public override bool CanRead { get { return false; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return true; } }
            public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { } public override int Read(byte[] b, int o2, int c) { throw new NotSupportedException(); }
            public override long Seek(long o2, SeekOrigin so) { throw new NotSupportedException(); } public override void SetLength(long v) { throw new NotSupportedException(); }
        }

        public void Write(Stream output)
        {
            ArcCountStream o = new ArcCountStream(output); List<Cd> cds = new List<Cd>(); long total = w.TotalBytes(), done = 0;
            foreach (ArchiveWriter.Item it in w.Items) { cds.Add(WriteEntry(o, it, ref done, total)); }
            long cdStart = o.Position;
            foreach (Cd c in cds) WriteCd(o, c);
            long cdSize = o.Position - cdStart; int n = cds.Count;
            if (n >= 0xFFFF || cdStart >= 0xFFFFFFFFL || cdSize >= 0xFFFFFFFFL)
            {
                long z64 = o.Position; W32(o, 0x06064b50); W64(o, 44); W16(o, 45); W16(o, 45); W32(o, 0); W32(o, 0); W64(o, n); W64(o, n); W64(o, cdSize); W64(o, cdStart);
                W32(o, 0x07064b50); W32(o, 0); W64(o, z64); W32(o, 1);
                W32(o, 0x06054b50); W16(o, 0); W16(o, 0); W16(o, Math.Min(n, 0xFFFF)); W16(o, Math.Min(n, 0xFFFF)); W32(o, (uint)Math.Min(cdSize, 0xFFFFFFFFL)); W32(o, (uint)Math.Min(cdStart, 0xFFFFFFFFL)); W16(o, 0);
            }
            else { W32(o, 0x06054b50); W16(o, 0); W16(o, 0); W16(o, n); W16(o, n); W32(o, (uint)cdSize); W32(o, (uint)cdStart); W16(o, 0); }
            o.Flush();
        }

        Cd WriteEntry(ArcCountStream o, ArchiveWriter.Item it, ref long done, long total)
        {
            Cd c = new Cd(); c.Name = it.Name; c.Dir = it.Dir; c.NameBytes = Encoding.UTF8.GetBytes(it.Name);
            bool ascii = true; foreach (byte b in c.NameBytes) if (b > 127) ascii = false;
            c.Flags = ascii ? 0 : 0x800; ArcUtil.ToDos(it.Mod, out c.Date, out c.Time); c.Offset = o.Position; c.USize = it.Size;
            bool enc = w.Encrypts(it); bool store = it.Dir || w.Level <= 0 || it.Size == 0 || ArcUtil.Matches(w.NoCompressPatterns, it.Name);
            bool aes = enc && w.ZipEncryption != ZipEncryption.ZipCrypto; int strength = w.ZipEncryption == ZipEncryption.Aes128 ? 1 : 3;
            c.ActualMethod = store ? 0 : 8; c.Method = aes ? 99 : c.ActualMethod; c.Aes = aes ? strength : 0;
            bool zip64 = it.Size >= 0xF0000000L; c.Zip64 = zip64;
            bool precrc = !enc && store && !it.Dir && it.Size > 0; bool desc = !it.Dir && !precrc && it.Size > 0;
            if (enc) c.Flags |= 1; if (desc) c.Flags |= 8;
            if (precrc) { uint crc = 0; byte[] buf = new byte[81920]; using (Stream s = it.Open()) { int n; while ((n = s.Read(buf, 0, buf.Length)) > 0) crc = Crc32.Update(crc, buf, 0, n); } c.Crc = crc; }
            if (enc && it.Size == 0) { c.Flags &= ~1; enc = false; aes = false; c.Method = c.ActualMethod; c.Aes = 0; }
            // local header
            MemoryStream ex = new MemoryStream();
            if (zip64) { W16(ex, 1); W16(ex, 16); W64(ex, precrc ? it.Size : 0); W64(ex, precrc ? it.Size : 0); }
            if (aes) { W16(ex, 0x9901); W16(ex, 7); W16(ex, 2); ex.WriteByte((byte)'A'); ex.WriteByte((byte)'E'); ex.WriteByte((byte)strength); W16(ex, c.ActualMethod); }
            W32(o, 0x04034b50); W16(o, aes || zip64 ? (aes ? 51 : 45) : 20); W16(o, c.Flags); W16(o, c.Method); W16(o, c.Time); W16(o, c.Date);
            W32(o, desc || aes ? 0 : c.Crc); if (precrc) { W32(o, zip64 ? 0xFFFFFFFFu : (uint)it.Size); W32(o, zip64 ? 0xFFFFFFFFu : (uint)it.Size); }
            else { W32(o, zip64 ? 0xFFFFFFFFu : 0); W32(o, zip64 ? 0xFFFFFFFFu : 0); }
            W16(o, c.NameBytes.Length); W16(o, (int)ex.Length); o.Write(c.NameBytes, 0, c.NameBytes.Length); byte[] exb = ex.ToArray(); o.Write(exb, 0, exb.Length);
            if (it.Dir || it.Size == 0) { c.CSize = 0; if (it.Dir) { c.Crc = 0; } return c; }
            long dataStart = o.Position; uint crc2 = 0; byte[] bf = new byte[81920];
            Stream sink = o; AesWriteStream aws = null; CryptoWriteStream cws = null;
            if (aes) { aws = new AesWriteStream(o, strength, w.Password); sink = aws; }
            else if (enc) { cws = new CryptoWriteStream(o, w.Password, (byte)(c.Time >> 8)); sink = cws; }
            Stream dst = sink; DeflateStream ds = null;
            if (!store) { ds = new DeflateStream(sink, w.Level <= 2 ? CompressionLevel.Fastest : CompressionLevel.Optimal, true); dst = ds; }
            using (Stream src = it.Open())
            {
                int n; while ((n = src.Read(bf, 0, bf.Length)) > 0) { crc2 = Crc32.Update(crc2, bf, 0, n); dst.Write(bf, 0, n); done += n; w.Report(it.Name, done, total); }
            }
            if (ds != null) ds.Dispose(); if (aws != null) aws.Finish();
            c.CSize = o.Position - dataStart; if (!precrc) c.Crc = crc2; if (aes) c.Crc = 0;
            if (desc)
            {
                W32(o, 0x08074b50); W32(o, aes ? 0 : c.Crc);
                if (zip64) { W64(o, c.CSize); W64(o, c.USize); } else { W32(o, (uint)c.CSize); W32(o, (uint)c.USize); }
            }
            if (c.CSize >= 0xFFFFFFFFL) c.Zip64 = true; return c;
        }

        void WriteCd(Stream o, Cd c)
        {
            MemoryStream ex = new MemoryStream(); bool bigS = c.USize >= 0xFFFFFFFFL || c.Zip64, bigC = c.CSize >= 0xFFFFFFFFL || c.Zip64, bigO = c.Offset >= 0xFFFFFFFFL;
            int z = (bigS ? 8 : 0) + (bigC ? 8 : 0) + (bigO ? 8 : 0);
            if (z > 0) { W16(ex, 1); W16(ex, z); if (bigS) W64(ex, c.USize); if (bigC) W64(ex, c.CSize); if (bigO) W64(ex, c.Offset); }
            if (c.Aes != 0) { W16(ex, 0x9901); W16(ex, 7); W16(ex, 2); ex.WriteByte((byte)'A'); ex.WriteByte((byte)'E'); ex.WriteByte((byte)c.Aes); W16(ex, c.ActualMethod); }
            int ver = c.Aes != 0 ? 51 : z > 0 ? 45 : 20;
            W32(o, 0x02014b50); W16(o, ver); W16(o, ver); W16(o, c.Flags); W16(o, c.Method); W16(o, c.Time); W16(o, c.Date); W32(o, c.Crc);
            W32(o, bigC ? 0xFFFFFFFFu : (uint)c.CSize); W32(o, bigS ? 0xFFFFFFFFu : (uint)c.USize);
            W16(o, c.NameBytes.Length); W16(o, (int)ex.Length); W16(o, 0); W16(o, 0); W16(o, 0); W32(o, c.Dir ? 0x10u : 0x20u); W32(o, bigO ? 0xFFFFFFFFu : (uint)c.Offset);
            o.Write(c.NameBytes, 0, c.NameBytes.Length); byte[] eb = ex.ToArray(); o.Write(eb, 0, eb.Length);
        }
    }

    // ================================================================ LZMA
    internal sealed class LzmaLen
    {
        public readonly ushort[] Choice = new ushort[2], Low = new ushort[16 << 3], Mid = new ushort[16 << 3], High = new ushort[256];
        public void Reset() { Lzma.Fill(Choice); Lzma.Fill(Low); Lzma.Fill(Mid); Lzma.Fill(High); }
    }

    internal static class Lzma
    {
        public static void Fill(ushort[] a) { for (int i = 0; i < a.Length; i++) a[i] = 1024; }
        public static int PosSlot(uint d)
        {
            if (d < 4) return (int)d; int n = 31; while (((d >> n) & 1) == 0) n--; return 2 * n + (int)((d >> (n - 1)) & 1);
        }
    }

    /// <summary>LZMA / LZMA2 decoder core (pull model: decodes exactly as many bytes as requested).</summary>
    internal sealed class LzmaDec
    {
        readonly ushort[] isMatch = new ushort[12 << 4], isRep = new ushort[12], isRepG0 = new ushort[12], isRepG1 = new ushort[12], isRepG2 = new ushort[12], isRep0Long = new ushort[12 << 4];
        readonly ushort[] posSlot = new ushort[4 << 6], posSpec = new ushort[1 + 128], align = new ushort[16];
        readonly LzmaLen lenDec = new LzmaLen(), repLenDec = new LzmaLen();
        ushort[] lit; int lc, lp, pb;
        byte[] win; int wmask, wpos; long processed;
        int state; uint rep0, rep1, rep2, rep3; int pendLen; uint pendDist; public bool Ended;
        uint range, code; byte[] inBuf = new byte[1 << 16]; int inPos, inEnd; Stream inStream;
        public long Remaining = long.MaxValue;

        public LzmaDec(long dictSize, long outHint)
        {
            long need = Math.Max(4096, Math.Min(dictSize, outHint)); long sz = 4096; while (sz < need) sz <<= 1;
            if (sz > (1L << 30)) throw new NotSupportedException("LZMA dictionary too large."); win = new byte[sz]; wmask = (int)sz - 1;
        }

        public void SetProps(int lc, int lp, int pb)
        {
            if (lc > 8 || lp > 4 || pb > 4) throw new InvalidDataException("Bad LZMA properties."); this.lc = lc; this.lp = lp; this.pb = pb; lit = new ushort[0x300 << (lc + lp)];
        }
        public void SetPropsByte(int d) { int lc = d % 9; d /= 9; SetProps(lc, d % 5, d / 5); }
        public void ResetState()
        {
            Lzma.Fill(isMatch); Lzma.Fill(isRep); Lzma.Fill(isRepG0); Lzma.Fill(isRepG1); Lzma.Fill(isRepG2); Lzma.Fill(isRep0Long);
            Lzma.Fill(posSlot); Lzma.Fill(posSpec); Lzma.Fill(align); lenDec.Reset(); repLenDec.Reset(); Lzma.Fill(lit);
            state = 0; rep0 = rep1 = rep2 = rep3 = 0; pendLen = 0; Ended = false;
        }
        public void ResetDict() { processed = 0; wpos = 0; }

        byte NextByte()
        {
            if (inPos >= inEnd)
            {
                if (inStream == null) return 0; inEnd = inStream.Read(inBuf, 0, inBuf.Length); inPos = 0; if (inEnd <= 0) { inEnd = 0; return 0; }
            }
            return inBuf[inPos++];
        }
        void InitRange() { NextByte(); code = 0; range = 0xFFFFFFFF; for (int i = 0; i < 4; i++) code = (code << 8) | NextByte(); }
        public void InitRange(Stream s) { inStream = s; inPos = inEnd = 0; InitRange(); }
        public void InitRange(byte[] data, int len) { inStream = null; inBuf = data; inPos = 0; inEnd = len; InitRange(); }

        int Bit(ushort[] p, int i)
        {
            uint pr = p[i], bound = (range >> 11) * pr; int b;
            if (code < bound) { range = bound; p[i] = (ushort)(pr + ((2048 - pr) >> 5)); b = 0; } else { range -= bound; code -= bound; p[i] = (ushort)(pr - (pr >> 5)); b = 1; }
            if (range < 0x1000000) { range <<= 8; code = (code << 8) | NextByte(); }
            return b;
        }
        int Tree(ushort[] p, int off, int bits) { int m = 1; for (int i = 0; i < bits; i++) m = (m << 1) + Bit(p, off + m); return m - (1 << bits); }
        int RevTree(ushort[] p, int off, int bits) { int m = 1, sym = 0; for (int i = 0; i < bits; i++) { int b = Bit(p, off + m); m = (m << 1) + b; sym |= b << i; } return sym; }
        uint Direct(int n)
        {
            uint r = 0;
            for (; n > 0; n--)
            {
                range >>= 1; code -= range; uint t = 0 - (code >> 31); code += range & t; r = (r << 1) + (t + 1);
                if (range < 0x1000000) { range <<= 8; code = (code << 8) | NextByte(); }
            }
            return r;
        }
        int DecLen(LzmaLen m, int ps)
        {
            if (Bit(m.Choice, 0) == 0) return Tree(m.Low, ps << 3, 3);
            if (Bit(m.Choice, 1) == 0) return 8 + Tree(m.Mid, ps << 3, 3);
            return 16 + Tree(m.High, 0, 8);
        }

        /// <summary>Appends raw bytes (LZMA2 uncompressed chunk) to the window.</summary>
        public void PutRaw(byte[] b, int o, int n) { for (int i = 0; i < n; i++) { win[wpos] = b[o + i]; wpos = (wpos + 1) & wmask; } processed += n; }

        public int Read(byte[] buf, int off, int count)
        {
            int produced = 0; int pbMask = (1 << pb) - 1, lpMask = (1 << lp) - 1;
            if (count > Remaining) count = (int)Remaining;
            while (produced < count && !Ended)
            {
                if (pendLen > 0)
                {
                    int n = Math.Min(pendLen, count - produced);
                    for (int i = 0; i < n; i++) { byte b = win[(wpos - (int)pendDist) & wmask]; win[wpos] = b; wpos = (wpos + 1) & wmask; buf[off + produced + i] = b; }
                    processed += n; produced += n; pendLen -= n; continue;
                }
                int ps = (int)(processed & pbMask);
                if (Bit(isMatch, (state << 4) + ps) == 0)
                {
                    int prev = processed > 0 ? win[(wpos - 1) & wmask] : 0; int lo = 0x300 * ((((int)(processed & lpMask)) << lc) + (prev >> (8 - lc)));
                    int sym = 1;
                    if (state >= 7)
                    {
                        int mb = win[(wpos - (int)rep0 - 1) & wmask], offs = 0x100;
                        do { mb <<= 1; int bit = mb & offs; int b = Bit(lit, lo + offs + bit + sym); sym = (sym << 1) | b; if (b == 0) offs &= ~bit; else offs &= bit; } while (sym < 0x100);
                    }
                    else do { sym = (sym << 1) | Bit(lit, lo + sym); } while (sym < 0x100);
                    byte ob = (byte)sym; win[wpos] = ob; wpos = (wpos + 1) & wmask; buf[off + produced++] = ob; processed++;
                    state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6; continue;
                }
                int len;
                if (Bit(isRep, state) != 0)
                {
                    if (processed == 0) throw new InvalidDataException("Corrupt LZMA data.");
                    if (Bit(isRepG0, state) == 0)
                    {
                        if (Bit(isRep0Long, (state << 4) + ps) == 0)
                        {
                            state = state < 7 ? 9 : 11; byte b = win[(wpos - (int)rep0 - 1) & wmask]; win[wpos] = b; wpos = (wpos + 1) & wmask; buf[off + produced++] = b; processed++; continue;
                        }
                    }
                    else
                    {
                        uint d;
                        if (Bit(isRepG1, state) == 0) d = rep1; else { if (Bit(isRepG2, state) == 0) d = rep2; else { d = rep3; rep3 = rep2; } rep2 = rep1; }
                        rep1 = rep0; rep0 = d;
                    }
                    len = DecLen(repLenDec, ps); state = state < 7 ? 8 : 11;
                }
                else
                {
                    rep3 = rep2; rep2 = rep1; rep1 = rep0; len = DecLen(lenDec, ps); state = state < 7 ? 7 : 10;
                    int slot = Tree(posSlot, (len < 4 ? len : 3) << 6, 6);
                    if (slot < 4) rep0 = (uint)slot;
                    else
                    {
                        int nd = (slot >> 1) - 1; rep0 = (uint)((2 | (slot & 1)) << nd);
                        if (slot < 14) rep0 += (uint)RevTree(posSpec, (int)rep0 - slot, nd);
                        else { rep0 += Direct(nd - 4) << 4; rep0 += (uint)RevTree(align, 0, 4); }
                        if (rep0 == 0xFFFFFFFF) { Ended = true; break; }
                    }
                }
                len += 2;
                if (rep0 >= processed || rep0 >= (uint)win.Length) throw new InvalidDataException("Corrupt LZMA data (distance).");
                pendLen = len; pendDist = rep0 + 1;
            }
            Remaining -= produced; return produced;
        }
    }

    internal sealed class LzmaDecoderStream : Stream
    {
        readonly LzmaDec d;
        public LzmaDecoderStream(Stream input, byte[] props, long outSize)
        {
            if (props == null || props.Length < 5) throw new InvalidDataException("Bad LZMA properties.");
            uint dict = BitConverter.ToUInt32(props, 1); d = new LzmaDec(dict, outSize); d.SetPropsByte(props[0]); d.ResetState(); d.InitRange(input); d.Remaining = outSize;
        }
        public override int Read(byte[] b, int o, int c) { return d.Read(b, o, c); }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { } public override long Seek(long o, SeekOrigin so) { throw new NotSupportedException(); } public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    internal sealed class Lzma2DecoderStream : Stream
    {
        readonly Stream inp; readonly LzmaDec d; long left; int chunkLeft; bool lzmaChunk, eof, needProps = true;
        public Lzma2DecoderStream(Stream input, byte dictProp, long outSize)
        {
            inp = input; left = outSize; long dict = dictProp >= 40 ? 0xFFFFFFFFL : (2L | (dictProp & 1)) << (dictProp / 2 + 11); d = new LzmaDec(dict, outSize);
        }
        int ReadByte0() { int b = inp.ReadByte(); if (b < 0) throw new EndOfStreamException("Truncated LZMA2 data."); return b; }
        bool NextChunk()
        {
            int ctrl = inp.ReadByte(); if (ctrl <= 0 && ctrl != 1 && ctrl != 2) { eof = true; return false; }
            if (ctrl == 1 || ctrl == 2)
            {
                chunkLeft = ((ReadByte0() << 8) | ReadByte0()) + 1; lzmaChunk = false; if (ctrl == 1) d.ResetDict(); return true;
            }
            if (ctrl < 0x80) throw new InvalidDataException("Bad LZMA2 control byte.");
            int usize = (((ctrl & 0x1F) << 16) | (ReadByte0() << 8) | ReadByte0()) + 1; int psize = ((ReadByte0() << 8) | ReadByte0()) + 1; int mode = (ctrl >> 5) & 3;
            if (mode == 3) d.ResetDict();
            if (mode >= 2) { d.SetPropsByte(ReadByte0()); needProps = false; }
            if (needProps) throw new InvalidDataException("LZMA2 stream without properties.");
            if (mode >= 1) d.ResetState();
            byte[] pk = ArcUtil.ReadBytes(inp, psize); d.InitRange(pk, psize); d.Remaining = usize; chunkLeft = usize; lzmaChunk = true; return true;
        }
        public override int Read(byte[] b, int o, int c)
        {
            int total = 0; if (c > left) c = (int)left;
            while (total < c && !eof)
            {
                if (chunkLeft == 0 && !NextChunk()) break;
                int n = Math.Min(c - total, chunkLeft);
                if (lzmaChunk) { n = d.Read(b, o + total, n); if (n == 0) throw new InvalidDataException("Corrupt LZMA2 chunk."); }
                else { ArcUtil.ReadFully(inp, b, o + total, n); d.PutRaw(b, o + total, n); }
                chunkLeft -= n; total += n; left -= n;
            }
            return total;
        }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { } public override long Seek(long o, SeekOrigin so) { throw new NotSupportedException(); } public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    /// <summary>Greedy LZMA encoder (hash chains + rep matches). Output is a raw LZMA stream; props are stored separately (7z coder properties).</summary>
    internal sealed class LzmaEnc
    {
        readonly ushort[] isMatch = new ushort[12 << 4], isRep = new ushort[12], isRepG0 = new ushort[12], isRepG1 = new ushort[12], isRepG2 = new ushort[12], isRep0Long = new ushort[12 << 4];
        readonly ushort[] posSlot = new ushort[4 << 6], posSpec = new ushort[1 + 128], align = new ushort[16], lit;
        readonly LzmaLen lenE = new LzmaLen(), repLenE = new LzmaLen();
        const int lc = 3, lp = 0, pb = 2;
        // range encoder
        ulong low; uint range = 0xFFFFFFFF; byte cache; long cacheSize = 1; readonly MemoryStream outS = new MemoryStream();

        LzmaEnc() { lit = new ushort[0x300 << (lc + lp)]; Lzma.Fill(isMatch); Lzma.Fill(isRep); Lzma.Fill(isRepG0); Lzma.Fill(isRepG1); Lzma.Fill(isRepG2); Lzma.Fill(isRep0Long); Lzma.Fill(posSlot); Lzma.Fill(posSpec); Lzma.Fill(align); Lzma.Fill(lit); lenE.Reset(); repLenE.Reset(); }

        void ShiftLow()
        {
            if ((uint)low < 0xFF000000u || (int)(low >> 32) != 0)
            {
                byte t = cache; do { outS.WriteByte((byte)(t + (byte)(low >> 32))); t = 0xFF; } while (--cacheSize != 0); cache = (byte)((uint)low >> 24);
            }
            cacheSize++; low = (low & 0x00FFFFFF) << 8;
        }
        void Enc(ushort[] p, int i, int bit)
        {
            uint pr = p[i], bound = (range >> 11) * pr;
            if (bit == 0) { range = bound; p[i] = (ushort)(pr + ((2048 - pr) >> 5)); } else { low += bound; range -= bound; p[i] = (ushort)(pr - (pr >> 5)); }
            while (range < 0x1000000) { range <<= 8; ShiftLow(); }
        }
        void EncTree(ushort[] p, int off, int bits, int sym) { int m = 1; for (int i = bits - 1; i >= 0; i--) { int b = (sym >> i) & 1; Enc(p, off + m, b); m = (m << 1) | b; } }
        void EncRev(ushort[] p, int off, int bits, int sym) { int m = 1; for (int i = 0; i < bits; i++) { int b = sym & 1; sym >>= 1; Enc(p, off + m, b); m = (m << 1) | b; } }
        void EncDirect(uint v, int n) { for (int i = n - 1; i >= 0; i--) { range >>= 1; if (((v >> i) & 1) != 0) low += range; while (range < 0x1000000) { range <<= 8; ShiftLow(); } } }
        void EncLen(LzmaLen m, int len, int ps)
        {
            if (len < 8) { Enc(m.Choice, 0, 0); EncTree(m.Low, ps << 3, 3, len); }
            else if (len < 16) { Enc(m.Choice, 0, 1); Enc(m.Choice, 1, 0); EncTree(m.Mid, ps << 3, 3, len - 8); }
            else { Enc(m.Choice, 0, 1); Enc(m.Choice, 1, 1); EncTree(m.High, 0, 8, len - 16); }
        }
        void EncDist(uint dist, int lenState)
        {
            int slot = Lzma.PosSlot(dist); EncTree(posSlot, lenState << 6, 6, slot);
            if (slot >= 4)
            {
                int nd = (slot >> 1) - 1; uint b = (uint)((2 | (slot & 1)) << nd), red = dist - b;
                if (slot < 14) EncRev(posSpec, (int)b - slot, nd, (int)red); else { EncDirect(red >> 4, nd - 4); EncRev(align, 0, 4, (int)(red & 15)); }
            }
        }

        public static byte[] Encode(byte[] data, int n, int level, out byte[] props)
        {
            long dict = 4096; while (dict < n && dict < (1L << 26)) dict <<= 1;
            props = new byte[5]; props[0] = (byte)((pb * 5 + lp) * 9 + lc); props[1] = (byte)dict; props[2] = (byte)(dict >> 8); props[3] = (byte)(dict >> 16); props[4] = (byte)(dict >> 24);
            LzmaEnc e = new LzmaEnc(); e.Run(data, n, (int)dict, level); return e.outS.ToArray();
        }

        static int Hash(byte[] d, int p) { return ((d[p] << 8) ^ (d[p + 1] << 4) ^ d[p + 2] ^ (d[p + 2] << 11)) & 0xFFFF; }

        void Run(byte[] d, int n, int dict, int level)
        {
            int depth = level <= 1 ? 4 : level <= 3 ? 16 : level <= 5 ? 48 : level <= 7 ? 128 : 400;
            int[] head = new int[1 << 16]; for (int i = 0; i < head.Length; i++) head[i] = -1; int[] prev = new int[Math.Max(n, 1)];
            int state = 0; uint[] reps = new uint[4]; int pos = 0; int pbMask = (1 << pb) - 1;
            while (pos < n)
            {
                int ps = pos & pbMask;
                int repLen = 0, repIdx = 0, rem = Math.Min(273, n - pos);
                for (int i = 0; i < 4; i++)
                {
                    long src = (long)pos - reps[i] - 1; if (src < 0) continue; int l = 0; while (l < rem && d[src + l] == d[pos + l]) l++;
                    if (l > repLen) { repLen = l; repIdx = i; }
                }
                int mLen = 0; uint mDist = 0;
                if (rem >= 3)
                {
                    int cand = head[Hash(d, pos)], tries = depth;
                    while (cand >= 0 && tries-- > 0)
                    {
                        int dist = pos - cand; if (dist > dict) break;
                        if (d[cand + mLen] == d[pos + mLen] || mLen == 0)
                        {
                            int l = 0; while (l < rem && d[cand + l] == d[pos + l]) l++;
                            if (l > mLen) { mLen = l; mDist = (uint)(dist - 1); if (l == rem) break; }
                        }
                        cand = prev[cand];
                    }
                }
                int adv;
                if (repLen >= 2 && repLen + 1 >= mLen)
                {
                    Enc(isMatch, (state << 4) + ps, 1); Enc(isRep, state, 1);
                    if (repIdx == 0) { Enc(isRepG0, state, 0); Enc(isRep0Long, (state << 4) + ps, 1); }
                    else
                    {
                        Enc(isRepG0, state, 1); uint dd = reps[repIdx];
                        if (repIdx == 1) Enc(isRepG1, state, 0); else { Enc(isRepG1, state, 1); Enc(isRepG2, state, repIdx - 2); if (repIdx == 3) reps[3] = reps[2]; reps[2] = reps[1]; }
                        reps[1] = reps[0]; reps[0] = dd;
                    }
                    EncLen(repLenE, repLen - 2, ps); state = state < 7 ? 8 : 11; adv = repLen;
                }
                else if (mLen >= 3 && !(mLen == 3 && mDist > 4095))
                {
                    Enc(isMatch, (state << 4) + ps, 1); Enc(isRep, state, 0); EncLen(lenE, mLen - 2, ps); EncDist(mDist, Math.Min(mLen - 2, 3));
                    reps[3] = reps[2]; reps[2] = reps[1]; reps[1] = reps[0]; reps[0] = mDist; state = state < 7 ? 7 : 10; adv = mLen;
                }
                else
                {
                    Enc(isMatch, (state << 4) + ps, 0);
                    int prevB = pos > 0 ? d[pos - 1] : 0; int lo = 0x300 * (((pos & ((1 << lp) - 1)) << lc) + (prevB >> (8 - lc)));
                    int sym = d[pos];
                    if (state >= 7)
                    {
                        int mb = d[pos - reps[0] - 1], offs = 0x100, s = sym | 0x100;
                        do { mb <<= 1; Enc(lit, lo + offs + (mb & offs) + (s >> 8), (s >> 7) & 1); s <<= 1; offs &= ~(mb ^ s); } while (s < 0x10000);
                    }
                    else { int ctx = 1; for (int i = 7; i >= 0; i--) { int b = (sym >> i) & 1; Enc(lit, lo + ctx, b); ctx = (ctx << 1) | b; } }
                    state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6; adv = 1;
                }
                for (int k = 0; k < adv; k++) { int q = pos + k; if (q + 2 < n) { int h = Hash(d, q); prev[q] = head[h]; head[h] = q; } }
                pos += adv;
            }
            for (int i = 0; i < 5; i++) ShiftLow();
        }
    }

    // ---------------------------------------------------------------- filters
    internal sealed class X86FilterStream : Stream
    {
        static readonly bool[] Allowed = { true, true, true, false, true, false, false, false };
        static readonly int[] BitNum = { 0, 1, 2, 2, 3, 3, 3, 3 };
        readonly Stream inp; readonly byte[] buf = new byte[1 << 16]; int start, conv, end; uint ip, state; bool eof;
        public X86FilterStream(Stream input) { inp = input; }
        static bool Ms(byte b) { return b == 0 || b == 0xFF; }
        int Convert(byte[] data, int size)
        {
            int bp = 0, prevPosT; uint prevMask = state & 7; if (size < 5) return 0; uint ipp = ip + 5; prevPosT = -1;
            for (;;)
            {
                int p = bp, limit = size - 4; for (; p < limit; p++) if ((data[p] & 0xFE) == 0xE8) break; bp = p; if (p >= limit) break;
                prevPosT = bp - prevPosT;
                if (prevPosT > 3) prevMask = 0;
                else
                {
                    prevMask = (prevMask << (prevPosT - 1)) & 7;
                    if (prevMask != 0) { byte b = data[p + 4 - BitNum[prevMask]]; if (!Allowed[prevMask] || Ms(b)) { prevPosT = bp; prevMask = ((prevMask << 1) & 7) | 1; bp++; continue; } }
                }
                prevPosT = bp;
                if (Ms(data[bp + 4]))
                {
                    uint src = ((uint)data[bp + 4] << 24) | ((uint)data[bp + 3] << 16) | ((uint)data[bp + 2] << 8) | data[bp + 1], dest;
                    for (;;)
                    {
                        dest = src - (ipp + (uint)bp); if (prevMask == 0) break;
                        int index = BitNum[prevMask] * 8; byte b = (byte)(dest >> (24 - index)); if (!Ms(b)) break; src = dest ^ ((1u << (32 - index)) - 1);
                    }
                    data[bp + 4] = (byte)(~(((dest >> 24) & 1) - 1)); data[bp + 3] = (byte)(dest >> 16); data[bp + 2] = (byte)(dest >> 8); data[bp + 1] = (byte)dest; bp += 5;
                }
                else { prevMask = ((prevMask << 1) & 7) | 1; bp++; }
            }
            prevPosT = bp - prevPosT; state = prevPosT > 3 ? 0 : ((prevMask << (prevPosT - 1)) & 7); return bp;
        }
        public override int Read(byte[] b, int o, int c)
        {
            while (conv == start && !eof)
            {
                if (start > 0) { Buffer.BlockCopy(buf, start, buf, 0, end - start); end -= start; start = conv = 0; }
                int n = inp.Read(buf, end, buf.Length - end); if (n <= 0) { eof = true; conv = end; break; } end += n;
                int done = Convert(buf, end); ip += (uint)done; conv = done; if (done == 0 && end == buf.Length) conv = end;
            }
            int m = Math.Min(c, conv - start); if (m <= 0) return 0; Buffer.BlockCopy(buf, start, b, o, m); start += m; return m;
        }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { } public override long Seek(long o, SeekOrigin so) { throw new NotSupportedException(); } public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    internal sealed class DeltaFilterStream : Stream
    {
        readonly Stream inp; readonly int dist; readonly byte[] hist = new byte[256]; int pos;
        public DeltaFilterStream(Stream input, int distance) { inp = input; dist = distance; }
        public override int Read(byte[] b, int o, int c)
        {
            int n = inp.Read(b, o, c);
            for (int i = 0; i < n; i++) { byte v = (byte)(b[o + i] + hist[(pos - dist) & 0xFF]); hist[pos & 0xFF] = v; b[o + i] = v; pos++; }
            return n;
        }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { } public override long Seek(long o, SeekOrigin so) { throw new NotSupportedException(); } public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    // ================================================================ 7z
    internal static class Sz7zAes
    {
        public static byte[] DeriveKey(string password, byte[] salt, int power)
        {
            byte[] pwd = Encoding.Unicode.GetBytes(password); byte[] key = new byte[32];
            if (power == 0x3F) { byte[] raw = new byte[salt.Length + pwd.Length]; Buffer.BlockCopy(salt, 0, raw, 0, salt.Length); Buffer.BlockCopy(pwd, 0, raw, salt.Length, pwd.Length); Buffer.BlockCopy(raw, 0, key, 0, Math.Min(32, raw.Length)); return key; }
            byte[] unit = new byte[salt.Length + pwd.Length + 8]; Buffer.BlockCopy(salt, 0, unit, 0, salt.Length); Buffer.BlockCopy(pwd, 0, unit, salt.Length, pwd.Length);
            int cnt = salt.Length + pwd.Length; long rounds = 1L << power;
            using (SHA256 sha = SHA256.Create())
            {
                for (long r = 0; r < rounds; r++)
                {
                    for (int k = 0; k < 8; k++) unit[cnt + k] = (byte)(r >> (8 * k));
                    sha.TransformBlock(unit, 0, unit.Length, null, 0);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0); return sha.Hash;
            }
        }
        public static void ParseProps(byte[] p, out int power, out byte[] salt, out byte[] iv)
        {
            if (p == null || p.Length < 1) throw new InvalidDataException("Bad 7zAES properties."); power = p[0] & 0x3F; salt = new byte[0]; iv = new byte[16];
            if ((p[0] & 0xC0) == 0) return; int b1 = p.Length > 1 ? p[1] : 0; int ss = ((p[0] >> 7) & 1) + (b1 >> 4), ivs = ((p[0] >> 6) & 1) + (b1 & 15);
            salt = new byte[ss]; Buffer.BlockCopy(p, 2, salt, 0, ss); Buffer.BlockCopy(p, 2 + ss, iv, 0, Math.Min(ivs, 16));
        }
    }

    internal sealed class SzAesDecStream : Stream
    {
        readonly Stream inp; readonly ICryptoTransform dec; readonly Aes aes; readonly byte[] buf = new byte[1 << 15]; int bpos, blen; long left;
        public SzAesDecStream(Stream input, byte[] props, string password, long outSize)
        {
            if (string.IsNullOrEmpty(password)) throw new ArchivePasswordException("A password is required.");
            int power; byte[] salt, iv; Sz7zAes.ParseProps(props, out power, out salt, out iv); byte[] key = Sz7zAes.DeriveKey(password, salt, power);
            aes = Aes.Create(); aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.None; dec = aes.CreateDecryptor(key, iv); inp = input; left = outSize;
        }
        public override int Read(byte[] b, int o, int c)
        {
            if (left <= 0) return 0;
            if (bpos >= blen)
            {
                byte[] raw = new byte[buf.Length]; int got = 0; while (got < raw.Length) { int n = inp.Read(raw, got, raw.Length - got); if (n <= 0) break; got += n; }
                got &= ~15; if (got == 0) return 0; blen = dec.TransformBlock(raw, 0, got, buf, 0); bpos = 0;
            }
            int m = (int)Math.Min(Math.Min(c, blen - bpos), left); Buffer.BlockCopy(buf, bpos, b, o, m); bpos += m; left -= m; return m;
        }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { } public override long Seek(long o, SeekOrigin so) { throw new NotSupportedException(); } public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    internal sealed class SzAesEncStream : Stream
    {
        readonly Stream o; readonly ICryptoTransform enc; readonly Aes aes; readonly byte[] pend = new byte[16]; int np; public long Written; public readonly byte[] Props;
        public SzAesEncStream(Stream output, string password)
        {
            o = output; byte[] salt = new byte[16], iv = new byte[16]; using (RandomNumberGenerator r = RandomNumberGenerator.Create()) { r.GetBytes(salt); r.GetBytes(iv); }
            Props = new byte[34]; Props[0] = 0xC0 | 19; Props[1] = 0xFF; Buffer.BlockCopy(salt, 0, Props, 2, 16); Buffer.BlockCopy(iv, 0, Props, 18, 16);
            aes = Aes.Create(); aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.None; enc = aes.CreateEncryptor(Sz7zAes.DeriveKey(password, salt, 19), iv);
        }
        public override void Write(byte[] b, int off, int c)
        {
            while (c > 0)
            {
                if (np == 0 && c >= 16)
                {
                    int n = c & ~15; byte[] t = new byte[n]; enc.TransformBlock(b, off, n, t, 0); o.Write(t, 0, n); Written += n; off += n; c -= n; continue;
                }
                int m = Math.Min(16 - np, c); Buffer.BlockCopy(b, off, pend, np, m); np += m; off += m; c -= m;
                if (np == 16) { byte[] t = new byte[16]; enc.TransformBlock(pend, 0, 16, t, 0); o.Write(t, 0, 16); Written += 16; np = 0; }
            }
        }
        public void Finish() { if (np > 0) { for (int i = np; i < 16; i++) pend[i] = 0; byte[] t = new byte[16]; enc.TransformBlock(pend, 0, 16, t, 0); o.Write(t, 0, 16); Written += 16; np = 0; } }
        public override bool CanRead { get { return false; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return true; } }
        public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { } public override int Read(byte[] b, int o2, int c) { throw new NotSupportedException(); }
        public override long Seek(long o2, SeekOrigin so) { throw new NotSupportedException(); } public override void SetLength(long v) { throw new NotSupportedException(); }
    }

    internal sealed class SzBytes
    {
        readonly byte[] d; public int Pos;
        public SzBytes(byte[] data) { d = data; }
        public int ReadByte() { if (Pos >= d.Length) throw new InvalidDataException("Truncated 7z header."); return d[Pos++]; }
        public ulong ReadNumber()
        {
            int first = ReadByte(), mask = 0x80; ulong v = 0;
            for (int i = 0; i < 8; i++) { if ((first & mask) == 0) { v += (ulong)(first & (mask - 1)) << (8 * i); return v; } v |= (ulong)ReadByte() << (8 * i); mask >>= 1; }
            return v;
        }
        public int ReadInt() { ulong v = ReadNumber(); if (v > int.MaxValue) throw new InvalidDataException("Number too large in 7z header."); return (int)v; }
        public uint ReadUInt32() { uint v = BitConverter.ToUInt32(d, Pos); Pos += 4; return v; }
        public ulong ReadUInt64() { ulong v = BitConverter.ToUInt64(d, Pos); Pos += 8; return v; }
        public byte[] ReadBytes(int n) { if (n < 0 || Pos + n > d.Length) throw new InvalidDataException("Truncated 7z header."); byte[] r = new byte[n]; Buffer.BlockCopy(d, Pos, r, 0, n); Pos += n; return r; }
        public bool[] ReadBits(int n) { bool[] r = new bool[n]; int cur = 0, mask = 0; for (int i = 0; i < n; i++) { if (mask == 0) { cur = ReadByte(); mask = 0x80; } r[i] = (cur & mask) != 0; mask >>= 1; } return r; }
        public bool[] ReadOptBits(int n) { if (ReadByte() != 0) { bool[] r = new bool[n]; for (int i = 0; i < n; i++) r[i] = true; return r; } return ReadBits(n); }
    }

    internal sealed class SzCoder { public string Id; public int NumIn = 1, NumOut = 1, InStart, OutStart; public byte[] Props; }
    internal sealed class SzFolder
    {
        public List<SzCoder> Coders = new List<SzCoder>(); public List<int[]> Bind = new List<int[]>(); public int[] Packed; public long[] OutSizes; public bool HasCrc; public uint Crc;
        public int PackStart, NumSubs = 1; public List<long> SubSizes = new List<long>(); public List<uint> SubCrcs = new List<uint>(); public List<bool> SubHas = new List<bool>();
        public int MainOut { get { int total = 0; foreach (SzCoder c in Coders) total += c.NumOut; for (int o = 0; o < total; o++) { bool bound = false; foreach (int[] b in Bind) if (b[1] == o) bound = true; if (!bound) return o; } return 0; } }
        public long UnpackSize { get { return OutSizes[MainOut]; } }
        public bool HasAes { get { foreach (SzCoder c in Coders) if (c.Id == "06f10701") return true; return false; } }
        public string MethodName
        {
            get
            {
                List<string> n = new List<string>();
                foreach (SzCoder c in Coders)
                    switch (c.Id)
                    {
                        case "00": n.Add("Copy"); break; case "030101": n.Add("LZMA"); break; case "21": n.Add("LZMA2"); break; case "06f10701": n.Add("7zAES"); break;
                        case "03": n.Add("Delta"); break; case "04": case "03030103": n.Add("BCJ"); break; case "040108": n.Add("Deflate"); break; case "040202": n.Add("BZip2"); break;
                        case "030401": n.Add("PPMd"); break; default: n.Add("Method" + c.Id); break;
                    }
                n.Reverse(); return string.Join(" ", n.ToArray());
            }
        }
    }
    internal sealed class SzStreamsInfo { public long PackPos; public List<long> PackSizes = new List<long>(); public List<SzFolder> Folders = new List<SzFolder>(); }
    internal sealed class SzTag { public int Folder = -1, Sub; public bool Empty; }

    internal sealed class SevenZipArchiveReader : ArchiveReader
    {
        readonly Stream s; readonly bool owns; readonly object lk = new object(); SzStreamsInfo main; long[] packOffsets;

        public SevenZipArchiveReader(Stream stream, bool ownsStream, string password)
        {
            s = stream; owns = ownsStream; Format = ArchiveFormat.SevenZip; Password = password;
            s.Position = 0; byte[] sh = ArcUtil.ReadBytes(s, 32);
            if (Crc32.Update(0, sh, 12, 20) != BitConverter.ToUInt32(sh, 8)) throw new InvalidDataException("7z start header CRC mismatch.");
            long off = BitConverter.ToInt64(sh, 12), size = BitConverter.ToInt64(sh, 20); uint crc = BitConverter.ToUInt32(sh, 28);
            if (size == 0) return;
            s.Position = 32 + off; byte[] hdr = ArcUtil.ReadBytes(s, (int)size);
            if (Crc32.Update(0, hdr, 0, hdr.Length) != crc) throw new InvalidDataException("7z header CRC mismatch.");
            while (true)
            {
                SzBytes br = new SzBytes(hdr); int id = br.ReadByte();
                if (id == 0x17)
                {
                    SzStreamsInfo si = ReadStreamsInfo(br); if (si.Folders.Count == 0) throw new InvalidDataException("Bad encoded 7z header.");
                    long[] po = PackOffsets(si); SzFolder f = si.Folders[0];
                    byte[] dec;
                    try { using (Stream st = OpenFolder(si, po, f)) dec = ArcUtil.ReadBytes(st, (int)f.UnpackSize); }
                    catch (ArchivePasswordException) { throw; }
                    catch (Exception) { if (f.HasAes) throw new ArchivePasswordException("Wrong password (cannot read the encrypted file list)."); throw; }
                    if (f.HasCrc && Crc32.Update(0, dec, 0, dec.Length) != f.Crc) { if (f.HasAes) throw new ArchivePasswordException("Wrong password (cannot read the encrypted file list)."); throw new InvalidDataException("7z header CRC mismatch."); }
                    hdr = dec; continue;
                }
                if (id != 1) throw new InvalidDataException("Bad 7z header."); ReadHeader(br); break;
            }
        }

        long[] PackOffsets(SzStreamsInfo si)
        {
            long[] r = new long[si.PackSizes.Count + 1]; long p = 32 + si.PackPos; for (int i = 0; i < si.PackSizes.Count; i++) { r[i] = p; p += si.PackSizes[i]; } r[si.PackSizes.Count] = p; return r;
        }

        SzStreamsInfo ReadStreamsInfo(SzBytes br)
        {
            SzStreamsInfo si = new SzStreamsInfo();
            while (true)
            {
                int id = (int)br.ReadNumber();
                if (id == 0) break;
                if (id == 6)
                {
                    si.PackPos = (long)br.ReadNumber(); int n = br.ReadInt();
                    while (true) { int pid = (int)br.ReadNumber(); if (pid == 0) break; if (pid == 9) for (int i = 0; i < n; i++) si.PackSizes.Add((long)br.ReadNumber()); else if (pid == 10) { bool[] def = br.ReadOptBits(n); for (int i = 0; i < n; i++) if (def[i]) br.ReadUInt32(); } else throw new InvalidDataException("Bad PackInfo."); }
                }
                else if (id == 7)
                {
                    if (br.ReadNumber() != 0xB) throw new InvalidDataException("Bad UnpackInfo."); int nf = br.ReadInt(); if (br.ReadByte() != 0) throw new NotSupportedException("External 7z data.");
                    int packIdx = 0;
                    for (int i = 0; i < nf; i++)
                    {
                        SzFolder f = new SzFolder(); int nc = br.ReadInt(); int totalIn = 0, totalOut = 0;
                        for (int c = 0; c < nc; c++)
                        {
                            SzCoder co = new SzCoder(); int flag = br.ReadByte(); int idl = flag & 15; byte[] idb = br.ReadBytes(idl); StringBuilder sb = new StringBuilder(); foreach (byte b in idb) sb.Append(b.ToString("x2")); co.Id = sb.ToString();
                            if ((flag & 0x10) != 0) { co.NumIn = br.ReadInt(); co.NumOut = br.ReadInt(); }
                            if ((flag & 0x20) != 0) co.Props = br.ReadBytes(br.ReadInt()); if ((flag & 0x80) != 0) throw new NotSupportedException("Alternative 7z coders.");
                            co.InStart = totalIn; co.OutStart = totalOut; totalIn += co.NumIn; totalOut += co.NumOut; f.Coders.Add(co);
                        }
                        for (int b = 0; b < totalOut - 1; b++) { int a = br.ReadInt(), o = br.ReadInt(); f.Bind.Add(new int[] { a, o }); }
                        int np = totalIn - (totalOut - 1); f.Packed = new int[np];
                        if (np == 1) { for (int k = 0; k < totalIn; k++) { bool bound = false; foreach (int[] b in f.Bind) if (b[0] == k) bound = true; if (!bound) { f.Packed[0] = k; break; } } }
                        else for (int k = 0; k < np; k++) f.Packed[k] = br.ReadInt();
                        f.OutSizes = new long[totalOut]; f.PackStart = packIdx; packIdx += np; si.Folders.Add(f);
                    }
                    int uid = (int)br.ReadNumber();
                    if (uid != 0xC) throw new InvalidDataException("Missing CodersUnpackSize.");
                    foreach (SzFolder f in si.Folders) for (int k = 0; k < f.OutSizes.Length; k++) f.OutSizes[k] = (long)br.ReadNumber();
                    while (true)
                    {
                        uid = (int)br.ReadNumber(); if (uid == 0) break;
                        if (uid == 10) { bool[] def = br.ReadOptBits(nf); for (int i = 0; i < nf; i++) if (def[i]) { si.Folders[i].HasCrc = true; si.Folders[i].Crc = br.ReadUInt32(); } } else throw new InvalidDataException("Bad UnpackInfo.");
                    }
                }
                else if (id == 8) ReadSubStreams(br, si);
                else throw new InvalidDataException("Unexpected 7z property " + id);
            }
            foreach (SzFolder f in si.Folders) if (f.SubSizes.Count == 0 && f.NumSubs == 1) { f.SubSizes.Add(f.UnpackSize); f.SubCrcs.Add(f.Crc); f.SubHas.Add(f.HasCrc); }
            return si;
        }

        void ReadSubStreams(SzBytes br, SzStreamsInfo si)
        {
            int id = (int)br.ReadNumber();
            if (id == 0xD) { foreach (SzFolder f in si.Folders) f.NumSubs = br.ReadInt(); id = (int)br.ReadNumber(); }
            foreach (SzFolder f in si.Folders)
            {
                f.SubSizes.Clear(); if (f.NumSubs == 0) continue; long sum = 0;
                if (id == 9) { for (int i = 0; i < f.NumSubs - 1; i++) { long sz = (long)br.ReadNumber(); f.SubSizes.Add(sz); sum += sz; } }
                else if (f.NumSubs > 1) throw new InvalidDataException("Missing substream sizes.");
                f.SubSizes.Add(f.UnpackSize - sum);
            }
            if (id == 9) id = (int)br.ReadNumber();
            int unknown = 0; foreach (SzFolder f in si.Folders) if (!(f.NumSubs == 1 && f.HasCrc)) unknown += f.NumSubs;
            foreach (SzFolder f in si.Folders) { f.SubCrcs.Clear(); f.SubHas.Clear(); if (f.NumSubs == 1 && f.HasCrc) { f.SubCrcs.Add(f.Crc); f.SubHas.Add(true); } else for (int i = 0; i < f.NumSubs; i++) { f.SubCrcs.Add(0); f.SubHas.Add(false); } }
            while (id != 0)
            {
                if (id == 10)
                {
                    bool[] def = br.ReadOptBits(unknown); int k = 0;
                    foreach (SzFolder f in si.Folders) { if (f.NumSubs == 1 && f.HasCrc) continue; for (int i = 0; i < f.NumSubs; i++, k++) if (def[k]) { f.SubCrcs[i] = br.ReadUInt32(); f.SubHas[i] = true; } }
                }
                else throw new InvalidDataException("Bad SubStreamsInfo.");
                id = (int)br.ReadNumber();
            }
        }

        void ReadHeader(SzBytes br)
        {
            int id = (int)br.ReadNumber();
            if (id == 2) { while (true) { int p = (int)br.ReadNumber(); if (p == 0) break; br.ReadBytes(br.ReadInt()); } id = (int)br.ReadNumber(); }
            if (id == 3) { ReadStreamsInfo(br); id = (int)br.ReadNumber(); }
            if (id == 4) { main = ReadStreamsInfo(br); packOffsets = PackOffsets(main); id = (int)br.ReadNumber(); }
            if (id != 5) { return; }
            int nf = br.ReadInt(); bool[] emptyStream = new bool[nf], emptyFile = null; string[] names = new string[nf]; long[] mt = new long[nf]; bool[] mtDef = new bool[nf]; uint[] attr = new uint[nf]; bool[] attrDef = new bool[nf];
            int nEmpty = 0;
            while (true)
            {
                int pid = (int)br.ReadNumber(); if (pid == 0) break; int size = br.ReadInt(); int end = br.Pos + size;
                switch (pid)
                {
                    case 0xE: emptyStream = br.ReadBits(nf); foreach (bool b in emptyStream) if (b) nEmpty++; break;
                    case 0xF: emptyFile = br.ReadBits(nEmpty); break;
                    case 0x11:
                        {
                            if (br.ReadByte() != 0) throw new NotSupportedException("External names."); byte[] nb = br.ReadBytes(end - br.Pos); int p = 0;
                            for (int i = 0; i < nf; i++) { int st = p; while (p + 1 < nb.Length && (nb[p] != 0 || nb[p + 1] != 0)) p += 2; names[i] = Encoding.Unicode.GetString(nb, st, p - st); p += 2; }
                            break;
                        }
                    case 0x14: { bool[] def = br.ReadOptBits(nf); if (br.ReadByte() != 0) break; for (int i = 0; i < nf; i++) if (def[i]) { mt[i] = (long)br.ReadUInt64(); mtDef[i] = true; } break; }
                    case 0x15: { bool[] def = br.ReadOptBits(nf); if (br.ReadByte() != 0) break; for (int i = 0; i < nf; i++) if (def[i]) { attr[i] = br.ReadUInt32(); attrDef[i] = true; } break; }
                }
                br.Pos = end;
            }
            int folder = 0, sub = 0, emptyIdx = 0;
            for (int i = 0; i < nf; i++)
            {
                ArchiveEntry e = new ArchiveEntry(); e.Index = i; e.Path = ArcUtil.NormalizePath(names[i] ?? ""); SzTag t = new SzTag(); e.Tag = t;
                if (mtDef[i]) { try { e.Modified = DateTime.FromFileTimeUtc(mt[i]).ToLocalTime(); } catch { } }
                bool isEmptyFile = false;
                if (emptyStream[i]) { t.Empty = true; isEmptyFile = emptyFile != null && emptyIdx < emptyFile.Length && emptyFile[emptyIdx]; emptyIdx++; e.IsDirectory = !isEmptyFile; e.Method = ""; }
                else
                {
                    while (main != null && folder < main.Folders.Count && sub >= main.Folders[folder].NumSubs) { folder++; sub = 0; }
                    if (main == null || folder >= main.Folders.Count) throw new InvalidDataException("7z file list does not match streams.");
                    SzFolder f = main.Folders[folder]; t.Folder = folder; t.Sub = sub; e.Size = f.SubSizes[sub]; if (f.SubHas[sub]) e.Crc = f.SubCrcs[sub];
                    e.IsEncrypted = f.HasAes; e.Method = f.MethodName; sub++;
                }
                if (attrDef[i] && (attr[i] & 0x10) != 0) e.IsDirectory = true;
                list.Add(e);
            }
            if (main != null) { for (int fi = 0; fi < main.Folders.Count; fi++) { long ps = 0; SzFolder f = main.Folders[fi]; for (int k = 0; k < f.Packed.Length; k++) ps += main.PackSizes[f.PackStart + k]; foreach (ArchiveEntry e in list) { SzTag t = (SzTag)e.Tag; if (t.Folder == fi && t.Sub == 0) e.PackedSize = ps; } } }
        }

        Stream OpenFolder(SzStreamsInfo si, long[] po, SzFolder f)
        {
            Stream[] packs = new Stream[f.Packed.Length];
            for (int k = 0; k < packs.Length; k++) { int pi = f.PackStart + k; packs[k] = new ArcSubStream(s, lk, po[pi], si.PackSizes[pi]); }
            return BuildOut(f, f.MainOut, packs);
        }

        Stream BuildOut(SzFolder f, int outIdx, Stream[] packs)
        {
            SzCoder c = null; foreach (SzCoder x in f.Coders) if (outIdx >= x.OutStart && outIdx < x.OutStart + x.NumOut) c = x;
            if (c == null) throw new InvalidDataException("Bad 7z coder graph.");
            Stream[] ins = new Stream[c.NumIn];
            for (int k = 0; k < c.NumIn; k++)
            {
                int g = c.InStart + k; int[] bp = null; foreach (int[] b in f.Bind) if (b[0] == g) bp = b;
                if (bp != null) ins[k] = BuildOut(f, bp[1], packs); else { int idx = Array.IndexOf(f.Packed, g); if (idx < 0) throw new InvalidDataException("Bad 7z coder graph."); ins[k] = packs[idx]; }
            }
            long size = f.OutSizes[outIdx];
            switch (c.Id)
            {
                case "00": return ins[0];
                case "030101": return new LzmaDecoderStream(ins[0], c.Props, size);
                case "21": return new Lzma2DecoderStream(ins[0], c.Props[0], size);
                case "06f10701": return new SzAesDecStream(ins[0], c.Props, Password, size);
                case "04": case "03030103": return new X86FilterStream(ins[0]);
                case "03": return new DeltaFilterStream(ins[0], (c.Props != null && c.Props.Length > 0 ? c.Props[0] : 0) + 1);
                case "040108": return new DeflateStream(ins[0], CompressionMode.Decompress);
                default: throw new NotSupportedException("7z method " + c.Id + " is not supported (supported: Copy, LZMA, LZMA2, Deflate, BCJ x86, Delta, AES).");
            }
        }

        static void Skip(Stream st, long n) { byte[] b = new byte[81920]; while (n > 0) { int r = st.Read(b, 0, (int)Math.Min(b.Length, n)); if (r <= 0) throw new EndOfStreamException(); n -= r; } }

        void CopyEntry(Stream src, ArchiveEntry e, Stream dest)
        {
            uint crc = 0; long left = e.Size; byte[] buf = new byte[81920]; long done = 0;
            try
            {
                while (left > 0) { int n = src.Read(buf, 0, (int)Math.Min(buf.Length, left)); if (n <= 0) throw new EndOfStreamException("7z data ended early."); crc = Crc32.Update(crc, buf, 0, n); dest.Write(buf, 0, n); left -= n; done += n; Report(e.Path, done, e.Size); }
            }
            catch (InvalidDataException) { if (e.IsEncrypted) throw new ArchivePasswordException("Wrong password or corrupt data in " + e.Path); throw; }
            catch (EndOfStreamException) { if (e.IsEncrypted) throw new ArchivePasswordException("Wrong password or corrupt data in " + e.Path); throw; }
            SzTag t = (SzTag)e.Tag; SzFolder f = main.Folders[t.Folder];
            if (f.SubHas[t.Sub] && crc != e.Crc) { if (e.IsEncrypted) throw new ArchivePasswordException("Wrong password (CRC mismatch) in " + e.Path); throw new InvalidDataException("CRC mismatch in " + e.Path); }
        }

        public override void Extract(ArchiveEntry e, Stream dest)
        {
            SzTag t = (SzTag)e.Tag; if (t.Empty || e.IsDirectory) return; SzFolder f = main.Folders[t.Folder];
            if (f.HasAes && string.IsNullOrEmpty(Password)) throw new ArchivePasswordException("A password is required for " + e.Path);
            using (Stream src = OpenFolder(main, packOffsets, f))
            {
                long skip = 0; for (int i = 0; i < t.Sub; i++) skip += f.SubSizes[i]; Skip(src, skip); CopyEntry(src, e, dest);
            }
        }

        public override void ExtractAll(string directory)
        {
            Directory.CreateDirectory(directory);
            foreach (ArchiveEntry e in list) { SzTag t = (SzTag)e.Tag; if (e.IsDirectory || (t.Empty)) ExtractTo(e, directory); }
            if (main == null) return;
            for (int fi = 0; fi < main.Folders.Count; fi++)
            {
                SzFolder f = main.Folders[fi]; List<ArchiveEntry> es = new List<ArchiveEntry>(); foreach (ArchiveEntry e in list) { SzTag t = (SzTag)e.Tag; if (t.Folder == fi) es.Add(e); }
                if (es.Count == 0) continue; if (f.HasAes && string.IsNullOrEmpty(Password)) throw new ArchivePasswordException("A password is required.");
                using (Stream src = OpenFolder(main, packOffsets, f))
                    foreach (ArchiveEntry e in es)
                    {
                        string full = ArcUtil.SafeJoin(directory, e.Path); Directory.CreateDirectory(Path.GetDirectoryName(full));
                        using (FileStream fs = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None)) CopyEntry(src, e, fs);
                        try { if (e.Modified.Year > 1980) File.SetLastWriteTime(full, e.Modified); } catch { }
                    }
            }
        }

        public override void Dispose() { if (owns) s.Dispose(); }
    }

    internal sealed class SevenZipArchiveWriter
    {
        readonly ArchiveWriter w;
        sealed class WFolder
        {
            public bool Lzma, Aes; public byte[] LzmaProps, AesProps; public long PackSize, Unpack, LzmaPacked; public List<long> Sizes = new List<long>(); public List<uint> Crcs = new List<uint>();
        }
        public SevenZipArchiveWriter(ArchiveWriter writer) { w = writer; }

        sealed class BW
        {
            public readonly MemoryStream M = new MemoryStream();
            public void B(int v) { M.WriteByte((byte)v); }
            public void N(long value)
            {
                ulong v = (ulong)value;
                for (int i = 0; i < 8; i++)
                    if (v < (1UL << (7 * (i + 1)))) { int first = ((0xFF00 >> i) & 0xFF) | (int)(v >> (8 * i)); B(first); for (int k = 0; k < i; k++) B((int)(v >> (8 * k))); return; }
                B(0xFF); for (int k = 0; k < 8; k++) B((int)(v >> (8 * k)));
            }
            public void U32(uint v) { for (int k = 0; k < 4; k++) B((int)(v >> (8 * k))); }
            public void U64(long v) { for (int k = 0; k < 8; k++) B((int)(v >> (8 * k))); }
            public void Bytes(byte[] b) { M.Write(b, 0, b.Length); }
            public void Bits(bool[] bits) { int cur = 0, mask = 0x80; foreach (bool b in bits) { if (b) cur |= mask; mask >>= 1; if (mask == 0) { B(cur); cur = 0; mask = 0x80; } } if (mask != 0x80) B(cur); }
        }

        static void WriteCoder(BW bw, byte[] id, byte[] props)
        {
            bw.B(id.Length | (props != null ? 0x20 : 0)); bw.Bytes(id); if (props != null) { bw.N(props.Length); bw.Bytes(props); }
        }
        static readonly byte[] IdCopy = { 0 }, IdLzma = { 3, 1, 1 }, IdAes = { 6, 0xF1, 7, 1 };

        static void WriteFolder(BW bw, WFolder f)
        {
            if (f.Lzma && f.Aes) { bw.N(2); WriteCoder(bw, IdLzma, f.LzmaProps); WriteCoder(bw, IdAes, f.AesProps); bw.N(0); bw.N(1); }
            else if (f.Lzma) { bw.N(1); WriteCoder(bw, IdLzma, f.LzmaProps); }
            else if (f.Aes) { bw.N(1); WriteCoder(bw, IdAes, f.AesProps); }
            else { bw.N(1); WriteCoder(bw, IdCopy, null); }
        }
        static void WriteOutSizes(BW bw, WFolder f) { bw.N(f.Unpack); if (f.Lzma && f.Aes) bw.N(f.LzmaPacked); }

        public void Write(Stream o)
        {
            if (!o.CanSeek) throw new NotSupportedException("7z output must be seekable.");
            long origin = o.Position; o.Write(new byte[32], 0, 32);
            List<WFolder> folders = new List<WFolder>(); List<ArchiveWriter.Item> streamItems = new List<ArchiveWriter.Item>();
            long total = w.TotalBytes(), done = 0; List<ArchiveWriter.Item> group = new List<ArchiveWriter.Item>(); long groupSize = 0;
            bool gEnc = false, gCopy = false;
            Action flush = delegate()
            {
                if (group.Count == 0) return;
                WFolder f = WriteGroup(o, group, gEnc, gCopy, ref done, total); folders.Add(f); group.Clear(); groupSize = 0;
            };
            foreach (ArchiveWriter.Item it in w.Items)
            {
                if (it.Dir || it.Size == 0) continue;
                bool enc = w.Encrypts(it), copy = w.Level <= 0 || ArcUtil.Matches(w.NoCompressPatterns, it.Name) || it.Size > 1500000000L;
                if (group.Count > 0 && (enc != gEnc || copy != gCopy || (!copy && groupSize + it.Size > w.SolidBlockSize))) flush();
                if (group.Count == 0) { gEnc = enc; gCopy = copy; }
                group.Add(it); groupSize += it.Size; streamItems.Add(it);
            }
            flush();

            BW hb = new BW(); hb.B(1);
            if (folders.Count > 0)
            {
                hb.B(4); hb.B(6); hb.N(0); hb.N(folders.Count); hb.B(9); foreach (WFolder f in folders) hb.N(f.PackSize); hb.B(0);
                hb.B(7); hb.B(0xB); hb.N(folders.Count); hb.B(0); foreach (WFolder f in folders) WriteFolder(hb, f);
                hb.B(0xC); foreach (WFolder f in folders) WriteOutSizes(hb, f); hb.B(0);
                hb.B(8); hb.B(0xD); foreach (WFolder f in folders) hb.N(f.Sizes.Count);
                bool multi = false; foreach (WFolder f in folders) if (f.Sizes.Count > 1) multi = true;
                if (multi) { hb.B(9); foreach (WFolder f in folders) for (int i = 0; i < f.Sizes.Count - 1; i++) hb.N(f.Sizes[i]); }
                hb.B(0xA); hb.B(1); foreach (WFolder f in folders) foreach (uint c in f.Crcs) hb.U32(c); hb.B(0); hb.B(0);
            }
            int n = w.Items.Count;
            if (n > 0)
            {
                hb.B(5); hb.N(n);
                bool[] es = new bool[n]; List<bool> ef = new List<bool>(); bool anyEmpty = false, anyEmptyFile = false;
                for (int i = 0; i < n; i++) { ArchiveWriter.Item it = w.Items[i]; if (it.Dir || it.Size == 0) { es[i] = true; anyEmpty = true; ef.Add(!it.Dir); if (!it.Dir) anyEmptyFile = true; } }
                if (anyEmpty) { BW t = new BW(); t.Bits(es); hb.B(0xE); hb.N(t.M.Length); hb.Bytes(t.M.ToArray()); }
                if (anyEmptyFile) { BW t = new BW(); t.Bits(ef.ToArray()); hb.B(0xF); hb.N(t.M.Length); hb.Bytes(t.M.ToArray()); }
                BW nm = new BW(); nm.B(0); foreach (ArchiveWriter.Item it in w.Items) { nm.Bytes(Encoding.Unicode.GetBytes(it.Name.TrimEnd('/'))); nm.B(0); nm.B(0); }
                hb.B(0x11); hb.N(nm.M.Length); hb.Bytes(nm.M.ToArray());
                hb.B(0x14); hb.N(2 + 8 * n); hb.B(1); hb.B(0); foreach (ArchiveWriter.Item it in w.Items) { long ft; try { ft = it.Mod.ToUniversalTime().ToFileTimeUtc(); } catch { ft = 0; } hb.U64(ft); }
                hb.B(0x15); hb.N(2 + 4 * n); hb.B(1); hb.B(0); foreach (ArchiveWriter.Item it in w.Items) hb.U32(it.Dir ? 0x10u : 0x20u);
                hb.B(0);
            }
            hb.B(0);
            byte[] hdr = hb.M.ToArray();
            if (n == 0) hdr = new byte[0];

            byte[] nextHeader = hdr;
            if (hdr.Length > 0 && (w.EncryptFileNames || (w.Level > 0 && hdr.Length > 64)))
            {
                WFolder hf = new WFolder(); hf.Lzma = w.Level > 0; hf.Aes = w.EncryptFileNames; hf.Unpack = hdr.Length; byte[] data = hdr;
                if (hf.Lzma) { data = LzmaEnc.Encode(hdr, hdr.Length, w.Level, out hf.LzmaProps); hf.LzmaPacked = data.Length; }
                long packPos = o.Position - (origin + 32);
                if (hf.Aes) { SzAesEncStream es2 = new SzAesEncStream(o, w.Password); es2.Write(data, 0, data.Length); es2.Finish(); hf.AesProps = es2.Props; hf.PackSize = es2.Written; }
                else { o.Write(data, 0, data.Length); hf.PackSize = data.Length; }
                BW eh = new BW(); eh.B(0x17); eh.B(6); eh.N(packPos); eh.N(1); eh.B(9); eh.N(hf.PackSize); eh.B(0);
                eh.B(7); eh.B(0xB); eh.N(1); eh.B(0); WriteFolder(eh, hf); eh.B(0xC); WriteOutSizes(eh, hf); eh.B(0xA); eh.B(1); eh.U32(Crc32.Update(0, hdr, 0, hdr.Length)); eh.B(0); eh.B(0);
                nextHeader = eh.M.ToArray();
            }
            long nhPos = o.Position; o.Write(nextHeader, 0, nextHeader.Length);
            byte[] sh = new byte[32]; sh[0] = 0x37; sh[1] = 0x7A; sh[2] = 0xBC; sh[3] = 0xAF; sh[4] = 0x27; sh[5] = 0x1C; sh[6] = 0; sh[7] = 4;
            Buffer.BlockCopy(BitConverter.GetBytes(nhPos - (origin + 32)), 0, sh, 12, 8); Buffer.BlockCopy(BitConverter.GetBytes((long)nextHeader.Length), 0, sh, 20, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(Crc32.Update(0, nextHeader, 0, nextHeader.Length)), 0, sh, 28, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(Crc32.Update(0, sh, 12, 20)), 0, sh, 8, 4);
            long end = o.Position; o.Position = origin; o.Write(sh, 0, 32); o.Position = end; o.Flush();
        }

        WFolder WriteGroup(Stream o, List<ArchiveWriter.Item> items, bool enc, bool copy, ref long done, long total)
        {
            WFolder f = new WFolder(); long start = o.Position; byte[] buf = new byte[81920]; long unpack = 0;
            if (copy)
            {
                SzAesEncStream es = enc ? new SzAesEncStream(o, w.Password) : null; Stream sink = enc ? (Stream)es : o;
                foreach (ArchiveWriter.Item it in items)
                {
                    uint crc = 0; long cnt = 0;
                    using (Stream src = it.Open()) { int n; while ((n = src.Read(buf, 0, buf.Length)) > 0) { crc = Crc32.Update(crc, buf, 0, n); sink.Write(buf, 0, n); cnt += n; done += n; w.Report(it.Name, done, total); } }
                    f.Sizes.Add(cnt); f.Crcs.Add(crc); unpack += cnt;
                }
                if (es != null) { es.Finish(); f.Aes = true; f.AesProps = es.Props; }
                f.Unpack = unpack; f.PackSize = o.Position - start; return f;
            }
            long totalSize = 0; foreach (ArchiveWriter.Item it in items) totalSize += it.Size;
            byte[] block = new byte[totalSize]; long pos = 0;
            foreach (ArchiveWriter.Item it in items)
            {
                using (Stream src = it.Open())
                {
                    long cnt = 0; int n; while (cnt < it.Size && (n = src.Read(block, (int)(pos + cnt), (int)Math.Min(it.Size - cnt, 1 << 20))) > 0) { cnt += n; done += n; w.Report(it.Name, done, total); }
                    if (cnt != it.Size) throw new IOException("File size changed while archiving: " + it.Name);
                }
                f.Sizes.Add(it.Size); f.Crcs.Add(Crc32.Update(0, block, (int)pos, (int)it.Size)); pos += it.Size;
            }
            byte[] packed = LzmaEnc.Encode(block, block.Length, w.Level, out f.LzmaProps); f.Lzma = true; f.LzmaPacked = packed.Length; f.Unpack = totalSize;
            if (enc) { SzAesEncStream es = new SzAesEncStream(o, w.Password); es.Write(packed, 0, packed.Length); es.Finish(); f.Aes = true; f.AesProps = es.Props; f.PackSize = es.Written; }
            else { o.Write(packed, 0, packed.Length); f.PackSize = packed.Length; }
            return f;
        }
    }

    // ================================================================ ISO 9660 (+ Joliet, Rock Ridge names)
    internal sealed class IsoTag { public long Offset, Size; }

    internal sealed class IsoArchiveReader : ArchiveReader
    {
        readonly Stream s; readonly bool owns; readonly object lk = new object(); readonly HashSet<long> seen = new HashSet<long>();

        public IsoArchiveReader(Stream stream, bool ownsStream)
        {
            s = stream; owns = ownsStream; Format = ArchiveFormat.Iso; byte[] pvd = null, joliet = null; byte[] sec = new byte[2048];
            for (long lba = 16; lba < 64 && (lba + 1) * 2048 <= s.Length; lba++)
            {
                s.Position = lba * 2048; ArcUtil.ReadFully(s, sec, 0, 2048); if (sec[1] != 'C' || sec[2] != 'D' || sec[3] != '0' || sec[4] != '0' || sec[5] != '1') break;
                if (sec[0] == 1 && pvd == null) pvd = (byte[])sec.Clone();
                else if (sec[0] == 2 && sec[88] == 0x25 && sec[89] == 0x2F && (sec[90] == 0x40 || sec[90] == 0x43 || sec[90] == 0x45)) joliet = (byte[])sec.Clone();
                else if (sec[0] == 255) break;
            }
            byte[] v = joliet ?? pvd; if (v == null) throw new InvalidDataException("No ISO 9660 volume descriptor found.");
            long ext = BitConverter.ToUInt32(v, 156 + 2), size = BitConverter.ToUInt32(v, 156 + 10);
            Walk(ext, size, "", joliet != null);
        }

        static DateTime Date7(byte[] d, int p) { try { return new DateTime(1900 + d[p], d[p + 1], d[p + 2], d[p + 3], d[p + 4], d[p + 5], DateTimeKind.Utc).ToLocalTime(); } catch { return new DateTime(1980, 1, 1); } }

        void Walk(long extent, long size, string prefix, bool joliet)
        {
            if (!seen.Add(extent) || size <= 0 || size > 256 * 1024 * 1024) return;
            byte[] d = new byte[size]; lock (lk) { s.Position = extent * 2048; ArcUtil.ReadFully(s, d, 0, d.Length); }
            List<ArchiveEntry> dirs = new List<ArchiveEntry>(); int pos = 0;
            while (pos < d.Length)
            {
                int len = d[pos]; if (len == 0) { pos = (pos / 2048 + 1) * 2048; continue; } if (pos + len > d.Length || len < 34) break;
                int nl = d[pos + 32]; byte first = d[pos + 33]; int flags = d[pos + 25];
                if (nl == 1 && (first == 0 || first == 1)) { pos += len; continue; }
                string name; if (joliet) name = Encoding.BigEndianUnicode.GetString(d, pos + 33, nl); else name = Encoding.ASCII.GetString(d, pos + 33, nl);
                int sc = name.IndexOf(';'); if (sc >= 0) name = name.Substring(0, sc); if (!joliet && name.EndsWith(".")) name = name.Substring(0, name.Length - 1);
                if (!joliet)
                {
                    int p = pos + 33 + nl + ((nl % 2) == 0 ? 1 : 0), end = pos + len; StringBuilder nm = null;
                    while (p + 4 <= end) { int l = d[p + 2]; if (l < 4 || p + l > end) break; if (d[p] == 'N' && d[p + 1] == 'M' && (d[p + 4] & 6) == 0) { if (nm == null) nm = new StringBuilder(); nm.Append(Encoding.UTF8.GetString(d, p + 5, l - 5)); } p += l; }
                    if (nm != null) name = nm.ToString();
                }
                ArchiveEntry e = new ArchiveEntry(); e.IsDirectory = (flags & 2) != 0; e.Path = prefix + name + (e.IsDirectory ? "/" : ""); e.Modified = Date7(d, pos + 18); e.Method = "ISO9660";
                long ex = BitConverter.ToUInt32(d, pos + 2), sz = BitConverter.ToUInt32(d, pos + 10); e.Size = e.IsDirectory ? 0 : sz; e.PackedSize = e.Size; e.Index = list.Count;
                IsoTag t = new IsoTag(); t.Offset = ex * 2048; t.Size = sz; e.Tag = t; list.Add(e); if (e.IsDirectory) { dirs.Add(e); }
                pos += len;
            }
            foreach (ArchiveEntry de in dirs) { IsoTag t = (IsoTag)de.Tag; Walk(t.Offset / 2048, t.Size, de.Path, joliet); }
        }

        public override void Extract(ArchiveEntry e, Stream dest)
        {
            if (e.IsDirectory) return; IsoTag t = (IsoTag)e.Tag; Stream src = new ArcSubStream(s, lk, t.Offset, t.Size); byte[] buf = new byte[81920]; long done = 0; int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0) { dest.Write(buf, 0, n); done += n; Report(e.Path, done, e.Size); }
        }
        public override Stream OpenRead(ArchiveEntry e) { if (e.IsDirectory) return new MemoryStream(); IsoTag t = (IsoTag)e.Tag; return new ArcSubStream(s, lk, t.Offset, t.Size); }
        public override void Dispose() { if (owns) s.Dispose(); }
    }

    internal sealed class IsoArchiveWriter
    {
        readonly ArchiveWriter w;
        sealed class Node
        {
            public string Name, Iso, Jol; public bool Dir; public List<Node> Kids = new List<Node>(); public ArchiveWriter.Item Item; public DateTime Mod; public long Size;
            public uint[] Ext = new uint[2]; public int[] DSize = new int[2]; public int[] Num = new int[2]; public uint DataExt; public Node Parent;
        }
        public IsoArchiveWriter(ArchiveWriter writer) { w = writer; }

        static string San(string s, int max) { StringBuilder b = new StringBuilder(); foreach (char c in s.ToUpperInvariant()) { b.Append((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' ? c : '_'); if (b.Length >= max) break; } return b.ToString(); }
        static string Uniq(HashSet<string> used, string stem, string ext, int max)
        {
            string id = ext.Length > 0 ? stem + "." + ext : stem; int n = 1;
            while (used.Contains(id)) { string suf = "~" + n++; string st = stem.Length + suf.Length > max ? stem.Substring(0, max - suf.Length) : stem; id = ext.Length > 0 ? st + suf + "." + ext : st + suf; }
            used.Add(id); return id;
        }
        static string JolSan(string s) { StringBuilder b = new StringBuilder(); foreach (char c in s) b.Append("*/:;?\\".IndexOf(c) >= 0 || c < 32 ? '_' : c); string r = b.ToString(); if (r.Length > 64) { string ext = Path.GetExtension(r); if (ext.Length > 10) ext = ""; r = r.Substring(0, 64 - ext.Length) + ext; } return r; }

        static void Both32(byte[] b, int p, uint v) { b[p] = (byte)v; b[p + 1] = (byte)(v >> 8); b[p + 2] = (byte)(v >> 16); b[p + 3] = (byte)(v >> 24); b[p + 4] = (byte)(v >> 24); b[p + 5] = (byte)(v >> 16); b[p + 6] = (byte)(v >> 8); b[p + 7] = (byte)v; }
        static void Both16(byte[] b, int p, int v) { b[p] = (byte)v; b[p + 1] = (byte)(v >> 8); b[p + 2] = (byte)(v >> 8); b[p + 3] = (byte)v; }
        static void Le32(byte[] b, int p, uint v) { b[p] = (byte)v; b[p + 1] = (byte)(v >> 8); b[p + 2] = (byte)(v >> 16); b[p + 3] = (byte)(v >> 24); }
        static void Be32(byte[] b, int p, uint v) { b[p] = (byte)(v >> 24); b[p + 1] = (byte)(v >> 16); b[p + 2] = (byte)(v >> 8); b[p + 3] = (byte)v; }
        static void Put(byte[] b, int p, string s, int len, bool ucs)
        {
            if (ucs) { for (int i = 0; i < len; i += 2) { b[p + i] = 0; b[p + i + 1] = 0x20; } byte[] e = Encoding.BigEndianUnicode.GetBytes(s); Buffer.BlockCopy(e, 0, b, p, Math.Min(e.Length, len)); }
            else { for (int i = 0; i < len; i++) b[p + i] = 0x20; byte[] e = Encoding.ASCII.GetBytes(s); Buffer.BlockCopy(e, 0, b, p, Math.Min(e.Length, len)); }
        }
        static void DateStr(byte[] b, int p, DateTime d) { string s = d.ToString("yyyyMMddHHmmss") + "00"; for (int i = 0; i < 16; i++) b[p + i] = (byte)s[i]; b[p + 16] = 0; }
        static void NoDate(byte[] b, int p) { for (int i = 0; i < 16; i++) b[p + i] = (byte)'0'; b[p + 16] = 0; }

        static int RecLen(int idLen) { return 33 + idLen + (idLen % 2 == 0 ? 1 : 0); }

        static void Record(byte[] b, ref int p, uint ext, uint size, bool dir, byte[] id, DateTime mod)
        {
            int len = RecLen(id.Length); b[p] = (byte)len; Both32(b, p + 2, ext); Both32(b, p + 10, size); DateTime u = mod.ToUniversalTime();
            b[p + 18] = (byte)Math.Max(0, u.Year - 1900); b[p + 19] = (byte)u.Month; b[p + 20] = (byte)u.Day; b[p + 21] = (byte)u.Hour; b[p + 22] = (byte)u.Minute; b[p + 23] = (byte)u.Second;
            b[p + 25] = (byte)(dir ? 2 : 0); Both16(b, p + 28, 1); b[p + 32] = (byte)id.Length; Buffer.BlockCopy(id, 0, b, p + 33, id.Length); p += len;
        }

        byte[] IdOf(Node n, int tree) { return tree == 0 ? Encoding.ASCII.GetBytes(n.Dir ? n.Iso : n.Iso + ";1") : Encoding.BigEndianUnicode.GetBytes(n.Jol); }
        string KeyOf(Node n, int tree) { return tree == 0 ? n.Iso : n.Jol; }

        List<Node> Sorted(Node d, int tree) { List<Node> k = new List<Node>(d.Kids); k.Sort(delegate(Node a, Node b) { return string.CompareOrdinal(KeyOf(a, tree), KeyOf(b, tree)); }); return k; }

        int DirSize(Node d, int tree)
        {
            int cur = 68; foreach (Node k in d.Kids) { int rl = RecLen(IdOf(k, tree).Length); if (cur % 2048 + rl > 2048) cur = (cur / 2048 + 1) * 2048; cur += rl; }
            return Math.Max(2048, (cur + 2047) / 2048 * 2048);
        }

        public void Write(Stream o)
        {
            if (!o.CanSeek) throw new NotSupportedException("ISO output must be seekable.");
            bool jol = w.Joliet; int trees = jol ? 2 : 1;
            Node root = new Node(); root.Dir = true; root.Mod = DateTime.Now; List<Node> files = new List<Node>(), dirs = new List<Node>(); dirs.Add(root);
            foreach (ArchiveWriter.Item it in w.Items)
            {
                string[] parts = it.Name.TrimEnd('/').Split('/'); Node cur = root;
                for (int i = 0; i < parts.Length; i++)
                {
                    bool last = i == parts.Length - 1; bool isDir = !last || it.Dir; Node f = null;
                    foreach (Node k in cur.Kids) if (k.Name == parts[i] && k.Dir == isDir) f = k;
                    if (f == null)
                    {
                        f = new Node(); f.Name = parts[i]; f.Dir = isDir; f.Parent = cur; f.Mod = it.Mod; cur.Kids.Add(f);
                        if (isDir) dirs.Add(f); else { f.Item = it; f.Size = it.Size; files.Add(f); if (it.Size >= 0xFFFFFFFFL) throw new NotSupportedException("ISO 9660 files must be smaller than 4 GB."); }
                    }
                    cur = f;
                }
            }
            foreach (Node d in dirs)
            {
                HashSet<string> u0 = new HashSet<string>(), u1 = new HashSet<string>();
                foreach (Node k in d.Kids)
                {
                    if (k.Dir) k.Iso = Uniq(u0, San(k.Name, 8), "", 8);
                    else { string ext = Path.GetExtension(k.Name).TrimStart('.'); string stem = Path.GetFileNameWithoutExtension(k.Name); k.Iso = Uniq(u0, San(stem, 8), San(ext, 3), 8); }
                    k.Jol = JolSan(k.Name); string jn = k.Jol; int c = 1; while (u1.Contains(jn.ToLowerInvariant())) { jn = JolSan(Path.GetFileNameWithoutExtension(k.Name)) + "~" + c++ + Path.GetExtension(k.Name); } k.Jol = jn; u1.Add(jn.ToLowerInvariant());
                }
            }
            List<Node>[] order = new List<Node>[2]; int[] ptSize = new int[2];
            for (int t = 0; t < trees; t++)
            {
                List<Node> l = new List<Node>(); l.Add(root); root.Num[t] = 1;
                for (int i = 0; i < l.Count; i++) foreach (Node k in Sorted(l[i], t)) if (k.Dir) { l.Add(k); k.Num[t] = l.Count; }
                order[t] = l; int sz = 0; foreach (Node d in l) { int idl = d == root ? 1 : IdOf(d, t).Length; sz += 8 + idl + (idl % 2); ptSize[t] = sz; }
                foreach (Node d in l) d.DSize[t] = DirSize(d, t);
            }
            uint sec = 16; uint pvdSec = sec++; uint svdSec = jol ? sec++ : 0; uint termSec = sec++; uint[] pl = new uint[2], pm = new uint[2];
            for (int t = 0; t < trees; t++) { uint n = (uint)((ptSize[t] + 2047) / 2048); pl[t] = sec; sec += n; pm[t] = sec; sec += n; }
            for (int t = 0; t < trees; t++) foreach (Node d in order[t]) { d.Ext[t] = sec; sec += (uint)(d.DSize[t] / 2048); }
            foreach (Node f in files) { f.DataExt = sec; sec += (uint)((f.Size + 2047) / 2048); }
            uint total = sec; uint metaSecs = files.Count > 0 ? files[0].DataExt : total; foreach (Node f in files) if (f.Size > 0) { metaSecs = f.DataExt; break; }
            byte[] img = new byte[(long)metaSecs * 2048]; DateTime now = DateTime.Now; string label = San(w.VolumeLabel ?? "CDROM", 32); if (label.Length == 0) label = "CDROM";

            for (int t = 0; t < trees; t++)
            {
                int b = (int)(t == 0 ? pvdSec : svdSec) * 2048; img[b] = (byte)(t == 0 ? 1 : 2); Encoding.ASCII.GetBytes("CD001").CopyTo(img, b + 1); img[b + 6] = 1;
                bool u = t == 1; Put(img, b + 8, "", 32, u); Put(img, b + 40, label, 32, u); Both32(img, b + 80, total);
                if (u) { img[b + 88] = 0x25; img[b + 89] = 0x2F; img[b + 90] = 0x45; }
                Both16(img, b + 120, 1); Both16(img, b + 124, 1); Both16(img, b + 128, 2048); Both32(img, b + 132, (uint)ptSize[t]);
                Le32(img, b + 140, pl[t]); Be32(img, b + 148, pm[t]); int rp = b + 156; Record(img, ref rp, root.Ext[t], (uint)root.DSize[t], true, new byte[] { 0 }, now);
                Put(img, b + 190, "", 128, u); Put(img, b + 318, "", 128, u); Put(img, b + 446, "", 128, u); Put(img, b + 574, "ArchiveLib", 128, u); Put(img, b + 702, "", 37, u); Put(img, b + 739, "", 37, u); Put(img, b + 776, "", 37, u);
                DateStr(img, b + 813, now); DateStr(img, b + 830, now); NoDate(img, b + 847); NoDate(img, b + 864); img[b + 881] = 1;
            }
            int tb = (int)termSec * 2048; img[tb] = 255; Encoding.ASCII.GetBytes("CD001").CopyTo(img, tb + 1); img[tb + 6] = 1;

            for (int t = 0; t < trees; t++)
            {
                int lp = (int)pl[t] * 2048, mp = (int)pm[t] * 2048;
                foreach (Node d in order[t])
                {
                    byte[] id = d == root ? new byte[] { 0 } : IdOf(d, t); int parent = d == root ? 1 : d.Parent.Num[t];
                    img[lp] = (byte)id.Length; Le32(img, lp + 2, d.Ext[t]); img[lp + 6] = (byte)parent; img[lp + 7] = (byte)(parent >> 8); Buffer.BlockCopy(id, 0, img, lp + 8, id.Length); lp += 8 + id.Length + (id.Length % 2);
                    img[mp] = (byte)id.Length; Be32(img, mp + 2, d.Ext[t]); img[mp + 6] = (byte)(parent >> 8); img[mp + 7] = (byte)parent; Buffer.BlockCopy(id, 0, img, mp + 8, id.Length); mp += 8 + id.Length + (id.Length % 2);
                }
                foreach (Node d in order[t])
                {
                    int p = (int)d.Ext[t] * 2048, start = p; Node par = d == root ? root : d.Parent;
                    Record(img, ref p, d.Ext[t], (uint)d.DSize[t], true, new byte[] { 0 }, d.Mod); Record(img, ref p, par.Ext[t], (uint)par.DSize[t], true, new byte[] { 1 }, par.Mod);
                    foreach (Node k in Sorted(d, t))
                    {
                        byte[] id = IdOf(k, t); int rl = RecLen(id.Length); if ((p - start) % 2048 + rl > 2048) p = start + ((p - start) / 2048 + 1) * 2048;
                        Record(img, ref p, k.Dir ? k.Ext[t] : k.DataExt, k.Dir ? (uint)k.DSize[t] : (uint)k.Size, k.Dir, id, k.Mod);
                    }
                }
            }
            o.Write(img, 0, img.Length); long written = metaSecs; long done = 0, tot = w.TotalBytes(); byte[] buf = new byte[81920];
            foreach (Node f in files)
            {
                if (f.Size == 0) continue; long pad = ((long)f.DataExt - written) * 2048; if (pad > 0) { o.Write(new byte[pad], 0, (int)pad); }
                long cnt = 0; using (Stream src = f.Item.Open()) { int n; while (cnt < f.Size && (n = src.Read(buf, 0, (int)Math.Min(buf.Length, f.Size - cnt))) > 0) { o.Write(buf, 0, n); cnt += n; done += n; w.Report(f.Item.Name, done, tot); } }
                if (cnt != f.Size) throw new IOException("File size changed while archiving: " + f.Item.Name);
                long rem = (2048 - f.Size % 2048) % 2048; if (rem > 0) o.Write(new byte[rem], 0, (int)rem); written = f.DataExt + (f.Size + 2047) / 2048;
            }
            if (written < total) { long pad = (total - written) * 2048; o.Write(new byte[pad], 0, (int)pad); }
            o.Flush();
        }
    }

}
