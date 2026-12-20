these cs files work on .net framework 4.x and require no nuget (one file each, no file needs another one):

Svg.cs      - SVG parser + renderer (CSS, animation, Bitmap/PNG/JPG/WPF)         docs/Svg.md
Webp.cs     - WebP decode (lossy+lossless+animated) and lossless encode          docs/Webp.md
WinIcon.cs  - .ico read / edit / write                                           docs/WinIcon.md
Zip.cs      - ZIP / 7z / ISO read+write, passwords, encrypted names (7z)         docs/Zip.md

raw links (replace with your own repo path):
"https://raw.githubusercontent.com/JassSidhu412/html-project/main/CSharp/Svg.cs"
"https://raw.githubusercontent.com/JassSidhu412/html-project/main/CSharp/Webp.cs"
"https://raw.githubusercontent.com/JassSidhu412/html-project/main/CSharp/WinIcon.cs"
"https://raw.githubusercontent.com/JassSidhu412/html-project/main/CSharp/Zip.cs"

references each file needs:
  Svg.cs      System, System.Core, System.Drawing, System.Xml        (+ WindowsBase, PresentationCore unless /define:NOWPF)
  Webp.cs     System, System.Core, System.Drawing                    (+ WindowsBase, PresentationCore unless /define:NOWPF)
  WinIcon.cs  System, System.Core, System.Drawing                    (+ WindowsBase, PresentationCore unless /define:NOWPF)
  Zip.cs      System, System.Core                                    (.NET Framework 4.5+)

Note: Don't use my Zip.cs(use built-in net frameworl 4.5's unstead) unless it's necessary to use password or 7z.
