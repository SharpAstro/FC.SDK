# SharpAstro.Canon.SDK.Raw

Canon CR2 and CR3 raw files decoded in pure managed C#, with no libraw, dcraw or EDSDK binary. It returns the
Bayer mosaic with its metadata (what stacking and calibration work on) and can also demosaic it into an RGB
image when you want to look at a frame. It is the sibling of
[SharpAstro.Canon.SDK](https://www.nuget.org/packages/SharpAstro.Canon.SDK): that package talks to the camera,
this one decodes the files the camera writes.

```bash
dotnet add package SharpAstro.Canon.SDK.Raw
```

## Usage

```csharp
using FC.SDK.Raw;

var raw = CanonRaw.Open("IMG_0001.CR3");          // or CanonRaw.FromBytes(bytes) for a file fetched over PTP
Console.WriteLine($"{raw.Width} x {raw.Height}, {raw.BitDepth} bit, {raw.CfaPattern}");
ushort[] mosaic = raw.BayerMosaic;               // one sample per photosite
var area = raw.ActiveArea;                        // the exposed part; the rest is the masked black reference

var image = CanonDemosaic.Render(raw, new CanonRenderOptions { Algorithm = CanonDemosaicAlgorithm.Ahd });
byte[]? preview = CanonRaw.ExtractThumbnailJpeg("IMG_0001.CR3");   // the camera's embedded JPEG
```

`raw.Exif` and `raw.MakerNote` carry the metadata, including the as-shot white balance and the colour matrix;
`CanonCameraProfiles` holds per-model sensor data.

## Depends on

[SharpAstro.Jpeg](https://www.nuget.org/packages/SharpAstro.Jpeg) (the lossless JPEG inside a CR2),
[SharpAstro.Tiff](https://www.nuget.org/packages/SharpAstro.Tiff) and
[SharpAstro.Exif](https://www.nuget.org/packages/SharpAstro.Exif), all from SharpAstro's Codecs.

Up to 4.0 this package was `FC.SDK.Raw`, now deprecated in favour of this id; the assembly and the `FC.SDK.Raw`
namespace kept their names. More on the formats and the camera side in the
[FC.SDK repository](https://github.com/SharpAstro/FC.SDK).
