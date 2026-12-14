"""Rebuild the bundled fonts using fontTools 4.x and Google's pinned variable font."""
from io import BytesIO
from pathlib import Path
from urllib.request import urlopen

from fontTools import subset
from fontTools.ttLib import TTFont
from fontTools.varLib.instancer import instantiateVariableFont

HERE = Path(__file__).resolve().parent
DEST = HERE.parents[1] / "src/PocketMusic/Assets/Icons"
REVISION = "10ecc14790612ca8fd164e3f4ffe9c16fc50d5b7"
URL = (f"https://raw.githubusercontent.com/google/material-design-icons/{REVISION}/"
       "variablefont/MaterialSymbolsRounded%5BFILL,GRAD,opsz,wght%5D.ttf")
codes = [int(line.split()[1], 16) for line in (HERE / "icons.txt").read_text().splitlines()]
source = urlopen(URL).read()
DEST.mkdir(parents=True, exist_ok=True)
for fill, suffix in enumerate(["Outlined", "Filled"]):
    font = TTFont(BytesIO(source), recalcTimestamp=False)
    subsetter = subset.Subsetter()
    subsetter.populate(unicodes=codes)
    subsetter.subset(font)
    instantiateVariableFont(font, {"FILL": fill, "GRAD": 0, "opsz": 24, "wght": 400}, inplace=True)
    family = "PocketMusic Symbols " + suffix
    for record in font["name"].names:
        if record.nameID in (1, 4, 6, 16):
            name = family.replace(" ", "") if record.nameID == 6 else family
            record.string = name.encode(record.getEncoding())
    font.save(DEST / f"MaterialSymbolsRounded-{suffix}.ttf")

icons = [line.split() for line in (HERE / "icons.txt").read_text().splitlines()]
constants = []
for name, code in icons:
    field = "".join(word.title() for word in name.split("_"))
    constants.append(
        f'    /// <summary>\n    /// Material symbol {name} (U+{code.upper()}).\n    /// </summary>\n'
        f'    public const string {field} = "\\u{code}";')
    if name == "check_circle":
        constants.append("    internal const string DownloadDone = CheckCircle;")
(DEST.parents[1] / "DesignSystem/Controls/Icons.cs").write_text(
    "namespace PocketMusic.DesignSystem.Controls;\n\n"
    "/// <summary>\n/// Lists the glyphs included in both bundled Material Symbols font subsets.\n/// </summary>\n"
    "public static class Icons\n{\n"
    + "\n\n".join(constants) + "\n}\n")
