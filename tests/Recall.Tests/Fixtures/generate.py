"""Optional regeneration with reportlab, no external sample documents."""
from pathlib import Path
from reportlab.pdfgen.canvas import Canvas
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.cidfonts import UnicodeCIDFont
from PIL import Image

folder = Path(__file__).parent
pdfmetrics.registerFont(UnicodeCIDFont("STSong-Light"))
c = Canvas(str(folder / "pages.pdf"), invariant=True)
for x, col in [(50, "Left"), (330, "Right")]:
    for y, row in [(700, "first"), (686, "second")]:
        c.drawString(x, y, f"{col} {row} text")
c.showPage()
c.showPage()
c.setFont("STSong-Light", 14)
c.drawString(100, 700, "中文测试")
c.setFont("Helvetica", 12)
c.drawString(100, 630, "café terminal")
c.save()
c = Canvas(str(folder / "image.pdf"), invariant=True)
c.drawInlineImage(Image.new("RGB", (32, 32), "blue"), 30, 100)
c.save()
