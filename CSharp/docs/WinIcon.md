# WinIcon.cs

Read, edit and write Windows `.ico` files (BMP and PNG layers, 1/4/8/16/24/32 bit).

Namespace: `ImageLib`  |  Needs no other file of this set.

## References

| Need | Value |
|---|---|
| Framework | .NET Framework 4.x (C# 5) |
| Assemblies | `System`, `System.Core`, `System.Drawing` |
| WPF part (optional) | `WindowsBase`, `PresentationCore` |
| Without WPF | compile with `/define:NOWPF` |

## class `WinIcon` : `IDisposable`

### Properties / fields

| Name | Type | Meaning |
|---|---|---|
| `Layers` | `IList<WinIconLayer>` (get) | all images, sorted by size |
| `Count` | `int` (get) | number of layers |
| `PngFromSize` | `int` (field, default 256) | new layers with a side >= this are stored as PNG on save |

### Creating (static)

| Member | Takes | Returns |
|---|---|---|
| `Load(path)` | `string` | `WinIcon` – file is read fully, **not locked** |
| `FromStream(stream)` | `Stream` | `WinIcon` |
| `FromBytes(data)` | `byte[]` | `WinIcon` |
| `FromIcon(icon)` | `System.Drawing.Icon` | `WinIcon` |
| `FromBitmap(bitmap, sizes)` | `Bitmap`, `params int[]` (none = 16,24,32,48,64,128,256) | `WinIcon` |
| `FromBitmapSource(source, sizes)` *(WPF)* | `BitmapSource`, `params int[]` | `WinIcon` |

### Editing layers

| Member | Takes | Returns |
|---|---|---|
| `Add(bitmap)` | `Bitmap` (size = its larger side, max 256) | `WinIconLayer` |
| `Add(bitmap, size)` | `Bitmap`, `int` 1-256 (resampled, aspect kept, centred; replaces same size) | `WinIconLayer` |
| `Add(argb, size)` | `int[]` ARGB pixels (size x size), `int` | `WinIconLayer` |
| `Remove(size)` | `int` | `bool` removed any |
| `Remove(layer)` | `WinIconLayer` | `bool` |
| `RemoveAt(index)` | `int` | `void` |
| `Clear()` | – | `void` |
| `Keep(sizes)` | `params int[]` – keep only these sizes | `void` |
| `Keep(predicate)` | `Predicate<WinIconLayer>` | `void` |
| `Has(size)` | `int` | `bool` |
| `Find(size)` | `int` | `WinIconLayer` (most colours of that size) or null |
| `BestLayer()` | – | `WinIconLayer` largest, then most colours |

### Getting images

| Member | Takes | Returns |
|---|---|---|
| `GetBitmap()` | – | `Bitmap` biggest layer with most colours (caller disposes) |
| `GetBitmap(size)` | `int` | `Bitmap` exactly size x size (exact layer, else nearest larger one resampled) |
| `ToIcon()` | – | `System.Drawing.Icon` with all layers |
| `ToIcon(size)` | `int` | `Icon` with only that size |
| `ToBitmapSource()` *(WPF)* | – | `BitmapSource` best layer |
| `ToBitmapSource(size)` *(WPF)* | `int` | `BitmapSource` |
| `ToBitmapSources()` *(WPF)* | – | `IList<BitmapSource>` one per layer |

### Saving

| Member | Takes | Returns |
|---|---|---|
| `Save(path)` | `string` | `void` |
| `Save(stream)` | `Stream` | `void` |
| `ToBytes()` | – | `byte[]` |

## class `WinIconLayer`

| Member | Type / takes | Returns |
|---|---|---|
| `Width`, `Height` | `int` (get) | |
| `BitsPerPixel` | `int` (get) | colour depth of stored image |
| `IsPng` | `bool` (get) | stored as PNG |
| `GetPixels()` | – | `int[]` straight ARGB (cached, do not modify) |
| `ToBitmap()` | – | `Bitmap` 32bpp ARGB (caller disposes) |
| `ToBitmapSource()` *(WPF)* | – | frozen `BitmapSource` |

## Example

```csharp
using ImageLib;
WinIcon ic = WinIcon.Load("app.ico");
ic.Keep(16, 32, 256);
ic.Add(new Bitmap("big.png"), 48);
ic.Save("app2.ico");
Bitmap best = ic.GetBitmap();
```
