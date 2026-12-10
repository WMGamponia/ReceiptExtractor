"""try_vision.upright() turns sideways phone photos upright and shrinks big ones to MAX_SIDE, like PhotoForModel.cs
(same fixtures as its tests).
Skipped in CI, which doesn't install Pillow."""

import io
import unittest
from pathlib import Path

from try_vision import MAX_SIDE, upright

FIXTURES = Path(__file__).resolve().parent.parent / "tests" / "ReceiptExtractor.Tests" / "Fixtures"

try:
    from PIL import Image
except ImportError:
    Image = None


@unittest.skipIf(Image is None, "needs Pillow")
class UprightTests(unittest.TestCase):
    def test_turns_a_sideways_photo_upright(self):
        with Image.open(io.BytesIO(upright(FIXTURES / "sideways-exif6.jpg"))) as im:
            self.assertEqual(im.size, (20, 40))
            self.assertLess(im.convert("L").getpixel((10, 5)), 50)     # top is black
            self.assertGreater(im.convert("L").getpixel((10, 35)), 200)  # bottom is white

    def test_leaves_an_upright_photo_as_it_is(self):
        path = FIXTURES / "upright.jpg"
        self.assertEqual(upright(path), path.read_bytes())

    def test_shrinks_a_big_photo_to_max_side(self):
        import tempfile
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "big.jpg"
            Image.new("RGB", (3060, 4080), "white").save(path, "JPEG")
            with Image.open(io.BytesIO(upright(path))) as im:
                self.assertEqual(MAX_SIDE, 1600)
                self.assertEqual(im.size, (1200, 1600))


if __name__ == "__main__":
    unittest.main()
