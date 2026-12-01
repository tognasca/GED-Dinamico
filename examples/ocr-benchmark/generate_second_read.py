"""Generate a separate, image-only corpus for the local second reading."""
import argparse
import json
from pathlib import Path
from tempfile import TemporaryDirectory

import pymupdf
from PIL import Image, ImageFilter
from reportlab.pdfgen import canvas


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    args.output.mkdir()
    manifest = {}
    for i in range(20):
        fields = {
            "numero_apolice": f"781042{i + 20}",
            "placa": "" if i % 5 == 0 else f"VIA3B{i + 20}",
            "inicio_vigencia": f"{i + 1:02}/12/2026",
        }
        name = f"scan-segunda-leitura-{i + 1:02}.pdf"
        manifest[name] = fields
        with TemporaryDirectory() as scratch:
            path = Path(scratch) / "page.pdf"
            pdf = canvas.Canvas(str(path))
            pdf.setFont("Helvetica-Bold", 19)
            pdf.drawString(49, 773, "Apólice de teste")
            labels = ("Número da apólice", "Placa", "Início da vigência")
            if i % 2 == 0:
                pdf.setFont("Helvetica-Bold", 11)
                pdf.drawCentredString(298, 703, "Identificação e vigência")
                for y in (713, 692, 669, 647):
                    pdf.line(45, y, 550, y)
                for x in (45, 550):
                    pdf.line(x, 647, x, 713)
                for x in (205, 380):
                    pdf.line(x, 647, x, 692)
                for x, label, value in zip((55, 215, 390), labels, fields.values()):
                    pdf.drawString(x, 677, label)
                    pdf.drawString(x, 655, value)
            else:
                for row, (label, value) in enumerate(zip(labels, fields.values())):
                    pdf.drawString(55, 704 - row * 25, label)
                    pdf.drawString(285, 704 - row * 25, value)
            pdf.save()
            with pymupdf.open(path) as original:
                raster = original[0].get_pixmap(dpi=145 + 10 * (i % 3), alpha=False)
                scan = Image.frombytes("RGB", (raster.width, raster.height), raster.samples)
            if i % 3:
                scan = scan.rotate((-1) ** i * (0.4 + 0.1 * (i % 4)), fillcolor="white")
                scan = scan.filter(ImageFilter.GaussianBlur(0.45))
            scan.save(args.output / name, resolution=150)
    (args.output / "expected.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
