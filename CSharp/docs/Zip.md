# Zip.cs

Read and write **ZIP**, **7z** and **ISO 9660** archives, with passwords. No native DLLs, no NuGet.

| Format | Read | Write | Password | Encrypt file names |
|---|---|---|---|---|
| ZIP | yes | yes | ZipCrypto, WinZip AES-128, AES-256 | **no** (not possible in ZIP, throws `NotSupportedException`) |
| 7z | yes | yes | AES-256 (7zAES) | **yes** (`EncryptFileNames = true`) |
| ISO | yes (ISO, Joliet, Rock Ridge) | yes (ISO + Joliet) | no (ISO has no encryption) | - |
| RAR | **no** | **no** | - | - (detected, throws `NotSupportedException`; RAR is a proprietary format) |

Files can be **excluded from encryption** (for example EPUB `mimetype`) and **excluded from compression**, by name pattern.
7z read support: Copy, LZMA, LZMA2, Deflate, BCJ x86, Delta, AES. (Not BCJ2, PPMd, BZip2.) 7z write: LZMA or Copy.

Namespace: `ArchiveLib`  |  Needs no other file of this set.

## References

| Need | Value |
|---|---|
| Framework | .NET Framework **4.5+** (C# 5) - 4.5 is needed for `DeflateStream` + `CompressionLevel` |
| Assemblies | `System`, `System.Core` (nothing else, not even `System.Drawing`) |

## enum `ArchiveFormat`
`Auto`, `Zip`, `SevenZip`, `Iso`, `Rar`

## enum `ZipEncryption`
`ZipCrypto`, `Aes128`, `Aes256`

## static class `Archive`

| Member | Takes | Returns |
|---|---|---|
| `Detect(path)` | `string` | `ArchiveFormat` by file signature (`Auto` = unknown) |
| `Detect(stream)` | seekable `Stream` | `ArchiveFormat` |
| `Open(path)` | `string` | `ArchiveReader` |
| `Open(path, password)` | `string`, `string` (null = none) | `ArchiveReader` |
| `Open(stream, password, ownsStream)` | seekable `Stream`, `string`, `bool` (true = reader closes the stream) | `ArchiveReader` |
| `ExtractAll(archivePath, directory)` | `string`, `string` | `void` |
| `ExtractAll(archivePath, directory, password)` | `string`, `string`, `string` | `void` |
| `FormatFromExtension(path)` | `string` | `ArchiveFormat` (`.7z` -> SevenZip, `.iso` -> Iso, else Zip) |

## class `ArchiveReader` : `IDisposable`

| Member | Takes | Returns |
|---|---|---|
| `Format` | (property) | `ArchiveFormat` |
| `Password` | (property, get/set) | `string` used for decrypting |
| `Entries` | (property) | `IList<ArchiveEntry>` |
| `Find(path)` | `string` | `ArchiveEntry` or null (case-insensitive) |
| `Extract(entry, destination)` | `ArchiveEntry`, `Stream` | `void` |
| `ExtractTo(entry, directory)` | `ArchiveEntry`, `string` | `string` full path written (rejects `..` paths) |
| `ExtractAll(directory)` | `string` | `void` (7z decodes each solid block once) |
| `ReadAllBytes(entry)` | `ArchiveEntry` | `byte[]` |
| `ReadAllText(entry)` | `ArchiveEntry` | `string` (UTF-8) |
| `OpenRead(entry)` | `ArchiveEntry` | `Stream` (memory copy; ISO: direct window) |
| `Progress` | event `EventHandler<ArchiveProgressEventArgs>` | set `e.Cancel = true` to abort |
| `Dispose()` | - | `void` |

## class `ArchiveEntry`

| Field / property | Type | Meaning |
|---|---|---|
| `Path` | `string` | path with `/`, directories end with `/` |
| `Name` | `string` (get) | last part of the path |
| `Size`, `PackedSize` | `long` | bytes (packed size of a 7z file = its solid block's size, on its first file) |
| `Modified` | `DateTime` | |
| `IsDirectory`, `IsEncrypted` | `bool` | |
| `Crc` | `uint` | CRC-32 (0 for ISO and AES-2 ZIP entries) |
| `Method` | `string` | e.g. `Deflate AES-256`, `LZMA2 7zAES`, `Store` |
| `Index` | `int` | position in `Entries` |

## class `ArchiveWriter`

### Options (public fields)

| Field | Type | Default | Meaning |
|---|---|---|---|
| `Format` | `ArchiveFormat` | `Zip` | `Zip`, `SevenZip`, `Iso` |
| `Password` | `string` | null | enables encryption (Zip, 7z) |
| `EncryptFileNames` | `bool` | false | 7z only, needs `Password` |
| `ZipEncryption` | `ZipEncryption` | `Aes256` | ZIP cipher |
| `Level` | `int` | 5 | 0 = store, 1-9 |
| `SolidBlockSize` | `long` | 32 MB | 7z: bytes compressed together in memory |
| `VolumeLabel` | `string` | `"CDROM"` | ISO |
| `Joliet` | `bool` | true | ISO: also write Joliet tree (long Unicode names) |
| `NoEncryptPatterns`, `NoCompressPatterns` | `List<string>` | empty | see patterns below |

### Methods

| Member | Takes | Returns |
|---|---|---|
| `new ArchiveWriter()` / `new ArchiveWriter(format)` | `ArchiveFormat` | |
| `AddFile(filePath)` | `string` | `void` (name = file name) |
| `AddFile(filePath, entryName)` | `string`, `string` | `void` |
| `AddDirectory(directory, prefix)` | `string`, `string` (null/"" = at root) | `void` recursive, keeps empty folders |
| `AddDirectory(directory, prefix, recursive)` | `string`, `string`, `bool` | `void` |
| `AddBytes(entryName, data)` | `string`, `byte[]` | `void` |
| `AddBytes(entryName, data, modified)` | `string`, `byte[]`, `DateTime` | `void` |
| `AddText(entryName, text)` | `string`, `string` (UTF-8) | `void` |
| `AddStream(entryName, length, opener, modified)` | `string`, `long`, `Func<Stream>`, `DateTime` | `void` (opener may be called twice) |
| `AddEmptyDirectory(entryName)` | `string` | `void` |
| `ExcludeFromEncryption(patterns)` | `params string[]` | `void` |
| `StoreWithoutCompression(patterns)` | `params string[]` | `void` |
| `Count` | (property) | `int` items added |
| `Save(path)` | `string` | `void` (partial file deleted on error) |
| `Save(stream)` | `Stream` (7z and ISO need seekable) | `void` |
| `Progress` | event `EventHandler<ArchiveProgressEventArgs>` | set `Cancel = true` to abort |

**Patterns:** case-insensitive, `*` and `?`. No `/` in the pattern = matches the file name only (`"*.xml"`, `"mimetype"`).
With `/` = matches the whole path (`"META-INF/container.xml"`).
**Order:** entries are written in the order added (EPUB: add `mimetype` first).
In ZIP an excluded entry is a normal unencrypted entry. In 7z it goes in a separate unencrypted block.

## class `ArchiveProgressEventArgs` : `EventArgs`
`string Entry`, `long Done`, `long Total` (bytes), `bool Cancel` (settable).

## Exceptions

| Exception | When |
|---|---|
| `ArchivePasswordException` (derives `Exception`) | password missing / wrong (also wrong password found by CRC or AES check) |
| `NotSupportedException` | RAR; unsupported 7z/ZIP method; ZIP + `EncryptFileNames`; ISO + `Password` |
| `InvalidDataException` | corrupt archive, CRC mismatch, path escaping the target folder |
| `OperationCanceledException` | `Cancel = true` in a `Progress` handler |
| `InvalidOperationException` | `EncryptFileNames` without `Password` |

## Examples

```csharp
using ArchiveLib;

// read
using (ArchiveReader r = Archive.Open("a.7z", "pass"))
{
    foreach (ArchiveEntry e in r.Entries) Console.WriteLine(e.Path + " " + e.Size);
    r.ExtractAll(@"C:\out");
}

// EPUB-style zip: mimetype first, stored and not encrypted, rest AES-256
ArchiveWriter w = new ArchiveWriter(ArchiveFormat.Zip);
w.Password = "pass";
w.ExcludeFromEncryption("mimetype");
w.StoreWithoutCompression("mimetype");
w.AddFile(@"book\mimetype", "mimetype");
w.AddDirectory(@"book\OEBPS", "OEBPS");
w.Save("book.epub");

// 7z with encrypted file names
ArchiveWriter s = new ArchiveWriter(ArchiveFormat.SevenZip);
s.Password = "pass"; s.EncryptFileNames = true;
s.AddDirectory(@"C:\data", "data");
s.Save("data.7z");

// ISO image
ArchiveWriter i = new ArchiveWriter(ArchiveFormat.Iso);
i.VolumeLabel = "BACKUP";
i.AddDirectory(@"C:\data", null);
i.Save("data.iso");
```
