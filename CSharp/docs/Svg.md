# Svg.cs

Parse an SVG once, render it as many times as needed (thread-safe) to `Bitmap`, PNG/JPG/BMP/GIF/TIFF or WPF `BitmapSource`.
Supports CSS (style sheets, selectors, `!important`, `var()`), gradients, patterns, clip-path, mask, `feGaussianBlur`, `<use>/<symbol>`,
text, embedded images, SMIL animation and CSS `@keyframes`. Scripts are ignored.
Not supported: markers, other filters, `textPath`, SMIL begin events (`id.end`, `click`), radial gradient reflect/repeat, `http(s)` images.

Namespace: `ImageLib`  |  Needs no other file of this set.

## References

| Need | Value |
|---|---|
| Framework | .NET Framework 4.x (C# 5) |
| Assemblies | `System`, `System.Core`, `System.Drawing`, `System.Xml` |
| WPF part (optional) | `WindowsBase`, `PresentationCore` |
| Without WPF | compile with `/define:NOWPF` (WPF methods are removed) |

## class `Svg`

### Properties / fields

| Name | Type | Meaning |
|---|---|---|
| `X`, `Y` | `double` (get) | `x`/`y` of root element, normally 0 |
| `Width`, `Height` | `double` (get) | intrinsic size in px (from `width/height`, else `viewBox`) |
| `ViewBox` | `RectangleF` (get) | root viewBox (or 0,0,Width,Height) |
| `HasViewBox` | `bool` (get) | true when the file has a viewBox |
| `PreserveAspectRatio` | `string` (get) | root attribute or null |
| `Root` | `SvgElement` (get) | root `<svg>` element |
| `Elements` | `List<SvgElement>` (get) | top-level child elements |
| `BaseDirectory` | `string` (get/set) | folder for relative `<image href>` |
| `Background` | `Color` (field) | background of renders, default transparent |
| `IsAnimated` | `bool` (get) | has SMIL / CSS animation |
| `Duration` | `double` (get) | seconds of one loop, 0 if static |

### Loading (static)

| Member | Takes | Returns |
|---|---|---|
| `Load(path)` | `string` file (`.svg`, `.svgz`) | `Svg` |
| `FromStream(stream)` | `Stream` | `Svg` |
| `FromBytes(data)` | `byte[]` (plain or gzip) | `Svg` |
| `Parse(xml)` | `string` | `Svg` |
| `GetElementById(id)` | `string` | `SvgElement` or null |

### Rendering to `System.Drawing`

Size `0` means "derive from the other value / intrinsic size". The drawing keeps its aspect ratio (`preserveAspectRatio`).

| Member | Takes | Returns |
|---|---|---|
| `Render()` | – | `Bitmap` intrinsic size, first frame |
| `Render(width, height)` | `int`, `int` | `Bitmap` |
| `Render(width, height, animated)` | `int`, `int`, `bool` (false = first frame) | `Bitmap` |
| `Render(width, height, animated, time)` | + `double` seconds | `Bitmap` frame at that time |
| `RenderView(viewW, viewH, zoom, panX, panY, animated, time)` | `int,int,double,double,double,bool,double` (zoom 1 = intrinsic size, pan in output px) | `Bitmap` of only the visible window |
| `RenderToBuffer(scan0, stride, width, height, animated, time)` | `IntPtr,int,int,int,bool,double` | `void` – writes premultiplied BGRA into your memory |
| `RenderViewToBuffer(scan0, stride, viewW, viewH, zoom, panX, panY, animated, time)` | `IntPtr,int,int,int,double,double,double,bool,double` | `void` |

### Saving

| Member | Takes | Returns |
|---|---|---|
| `Save(file)` | `string` (extension picks format: png jpg bmp gif tif) | `void` |
| `Save(file, width, height)` | `string,int,int` | `void` |
| `Save(file, width, height, animated, time)` | `string,int,int,bool,double` | `void` |
| `GetFrameCount(fps)` | `int` | `int` frames in one loop (1 if static) |
| `RenderFrames(fps, width, height)` | `int,int,int` | `IEnumerable<Bitmap>` (lazy, dispose each) |
| `SaveFrames(filenamePattern, fps, width, height)` | `string` like `out\f.png`, `int,int,int` | `List<string>` files `f_0000.png` … |
| `SaveFrames(filenamePattern)` | `string` (30 fps, intrinsic size) | `int` count |
| `SaveSpriteSheet(file, fps, columns, width, height)` | `string,int,int,int,int` (`columns` 0 = auto grid) | `int` frame count |

### WPF (removed by `/define:NOWPF`)

| Member | Takes | Returns |
|---|---|---|
| `ToBitmapSource()` | – | frozen `BitmapSource` (Pbgra32) |
| `ToBitmapSource(width, height)` | `int,int` | `BitmapSource` |
| `ToBitmapSource(width, height, animated, time)` | `int,int,bool,double` | `BitmapSource` |
| `ViewToBitmapSource(viewW, viewH, zoom, panX, panY, animated, time)` | like `RenderView` | `BitmapSource` |
| `RenderTo(writeableBitmap, animated, time)` | `WriteableBitmap` (Pbgra32), `bool`, `double` – UI thread | `void` |
| `ToWriteableBitmap(width, height)` | `int,int` | `WriteableBitmap` |
| `RenderFramesWpf(fps, width, height)` | `int,int,int` | `List<BitmapSource>` |

## class `SvgElement`

| Name | Type | Meaning |
|---|---|---|
| `Name` | `string` | local tag name, `"#text"` for text nodes |
| `Id` | `string` | id attribute |
| `Text` | `string` | text of a `#text` node |
| `Parent` | `SvgElement` | parent (null for root) |
| `Children` | `List<SvgElement>` | child nodes |
| `Attributes` | `Dictionary<string,string>` | raw attributes (`xlink:href` is stored as `href`) |
| `Style` | `Dictionary<string,string>` | cascaded CSS declarations |
| `Classes` | `string[]` | class names |
| `X`, `Y`, `Width`, `Height` | `double` | basic geometry from attributes (px) |
| `GetAttribute(name)` | takes `string`, returns `string` | CSS value first, then attribute, or null |

## Example

```csharp
using ImageLib;
Svg svg = Svg.Load("logo.svg");
using (var bmp = svg.Render(512, 0)) bmp.Save("logo.png");
svg.SaveSpriteSheet("sheet.png", 12, 0, 128, 128);   // animated svg -> sprite sheet
```
