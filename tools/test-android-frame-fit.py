"""Compare a frozen Android video screenshot with its decoded source frame.

Usage: python tools/test-android-frame-fit.py frame.png screen.png X Y WIDTH HEIGHT
The last four values describe the player viewport in the screenshot, excluding
system insets. Capture the frame with controls hidden and use a detailed image.
"""

import argparse
from statistics import mean

from PIL import Image, ImageChops, ImageStat


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("frame")
    parser.add_argument("screen")
    parser.add_argument("viewport", type=int, nargs=4)
    args = parser.parse_args()
    x, y, width, height = args.viewport
    with Image.open(args.frame) as reference, Image.open(args.screen) as screen:
        if min(width, height) <= 0 or min(x, y) < 0 or x + width > screen.width or y + height > screen.height:
            parser.error("Viewport must lie inside the screenshot")
        scale = min(width / reference.width, height / reference.height)
        w, h = round(reference.width * scale), round(reference.height * scale)
        left, top = x + (width - w) // 2, y + (height - h) // 2
        actual = screen.crop((left, top, left + w, top + h))
        sample = reference.convert("RGB")
        sample.thumbnail((320, 320), Image.Resampling.LANCZOS)
        if max(ImageStat.Stat(sample).stddev) < 10:
            parser.error("Choose a source frame with visible detail")
        actual = actual.convert("RGB").resize(sample.size, Image.Resampling.LANCZOS)
        error = mean(ImageStat.Stat(ImageChops.difference(sample, actual)).mean)
        print(f"Expected video at ({left}, {top}), {w} x {h}. Mean pixel error {error:.2f}/255.")
        if error > 5:
            raise SystemExit("Displayed frame does not match the source at the expected size and position")


if __name__ == "__main__":
    main()
