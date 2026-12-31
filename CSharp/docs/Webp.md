# Webp.cs

WebP decoder and encoder without native DLLs.
Decode: lossy (VP8), lossless (VP8L), alpha, animation. Encode: **lossless only** (still or animated), no lossy encoder.
`Webp.FromFile(path)` works like `System.Drawing.Bitmap`: it reads the header only and keeps the file **locked** until `Dispose()`.

Namespace: `ImageLib`  |  Needs no other file of this set.

## References

| Need | Value |
|---|---|
| Framework | .NET Framework 4.x (C# 5) |
| Assemblies | `System`, `System.Core`, `System.Drawing` |
| WPF part (optional) | `WindowsBase`, `PresentationCore` |
| Without WPF | compile with `/define:NOWPF` |
| Credit | VP8 tables from libwebp (BSD-3-Clause, Google) |

## class `Webp` : `IDisposable`

### Properties (all read-only)

| Name | Type | Meaning |
|---|---|---|
| `FileName` | `string` | path (null if opened from memory) |
| `FileSize` | `long` | bytes |
| `Width`, `Height` | `int` | canvas size |
| `HasAlpha` | `bool` | |
| `IsAnimated` | `bool` | |
| `IsLossless` | `bool` | first frame is VP8L |
| `LoopCount` | `int` | 0 = forever |
| `BackgroundColor` | `int` | ARGB from ANIM chunk (not used when decoding) |
| `FrameCount` | `int` | |
| `Frames` | `IList<WebpFrameInfo>` | per-frame info |
| `TotalDuration` | `int` | ms |

### Opening (static)

| Member | Takes | Returns |
|---|---|---|
| `FromFile(path)` | `string` | `Webp` – file stays locked until `Dispose` |
| `FromFile(path, lockFile)` | `string`, `bool` (false = read into memory, no lock) | `Webp` |
| `FromBytes(data)` | `byte[]` | `Webp` |
| `FromStream(stream)` | `Stream` | `Webp` (copied) |
| `TryGetSize(path, out width, out height)` | `string`, `out int`, `out int` | `bool` – header only, no lock kept |
| `Load(path)` | `string` | `Bitmap` first frame, file closed |

### Decoding

| Member | Takes | Returns |
|---|---|---|
| `GetPixels(index)` | `int` frame | `int[]` straight ARGB, canvas size |
| `GetBitmap(index)` | `int` | `Bitmap` (32bpp ARGB) |
| `ToBitmap()` | – | `Bitmap` frame 0 (also `implicit operator Bitmap`) |
| `GetFrames()` | – | `IEnumerable<WebpFrame>` (dispose each) |
| `Dispose()` | – | `void` – releases the file |
| `ArgbToBitmap(pixels, width, height)` (static) | `int[],int,int` | `Bitmap` |
| `BitmapToArgb(bitmap)` (static) | `Bitmap` | `int[]` |

### Encoding (static, lossless)

| Member | Takes | Returns |
|---|---|---|
| `Encode(bitmap)` | `Bitmap` | `byte[]` |
| `Encode(bitmap, options)` | `Bitmap`, `WebpOptions` | `byte[]` |
| `EncodeArgb(argb, width, height, options)` | `int[],int,int,WebpOptions` (options may be null) | `byte[]` |
| `EncodeAnimated(frames, durationsMs, options)` | `IList<Bitmap>`, `IList<int>`, `WebpOptions` | `byte[]` |
| `Save(bitmap, filename)` | `Bitmap`, `string` | `void` (animated GIF -> animated WebP) |
| `Save(bitmap, filename, options)` | + `WebpOptions` | `void` |

### WPF (removed by `/define:NOWPF`)

| Member | Takes | Returns |
|---|---|---|
| `ToBitmapSource()` | – | frozen `BitmapSource` (Bgra32), frame 0 |
| `ToBitmapSource(frameIndex)` | `int` | `BitmapSource` |
| `BitmapSourceToArgb(src, out width, out height)` (static) | `BitmapSource` | `int[]` |
| `Encode(bitmapSource, options)` (static) | `BitmapSource`, `WebpOptions` | `byte[]` |
| `EncodeAnimated(frames, durationsMs, options)` (static) | `IList<BitmapSource>`, `IList<int>`, `WebpOptions` | `byte[]` |

## Extension methods (`static class WebpExtensions`)

| Member | Takes | Returns |
|---|---|---|
| `bitmap.SaveWebp(filename)` | `string` | `void` – animated if the bitmap is a multi-frame image (GIF) |
| `bitmap.SaveWebp(filename, options)` | `string`, `WebpOptions` | `void` |
| `bitmap.SaveWebp(stream)` | `Stream` | `void` |
| `frames.SaveWebp(filename, frameDurationMs)` | `IList<Bitmap>`, `string`, `int` | `void` |
| `frames.SaveWebp(filename, durationsMs, options)` | `IList<Bitmap>`, `string`, `IList<int>`, `WebpOptions` | `void` |
| `bitmapSource.SaveWebp(filename)` *(WPF)* | `string` | `void` |
| `frames.SaveWebp(filename, frameDurationMs)` *(WPF, `IList<BitmapSource>`)* | `string`, `int` | `void` |

## Small types

| Type | Members |
|---|---|
| `WebpOptions` | `int Effort` (0-9, default 4), `int LoopCount` (0 = forever) |
| `WebpFrameInfo` | `int X, Y, Width, Height, Duration` (ms), `bool Blend`, `bool DisposeToBackground` |
| `WebpFrame` : `IDisposable` | `Bitmap Bitmap`, `int Duration` |

## Example

```csharp
using ImageLib;
using (Webp w = Webp.FromFile("a.webp")) { Bitmap b = w.ToBitmap(); }   // file locked until Dispose
new Bitmap("a.png").SaveWebp("a.webp");
```
```
bmp.SaveWebpLossy("out.webp", 80);                  // quality 0..100
Webp.SaveLossy(bmp, "out.webp", 80);                // same thing
byte[] data = Webp.EncodeLossy(bmp, 80);
Webp.Save(bmp, "out.webp", new WebpOptions { Lossy = true, Quality = 80 });
```
