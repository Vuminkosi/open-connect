"""Small in-memory inputs for detector startup checks."""

import io

from PIL import Image

from openconnect_security.media import ValidatedImage, validate_and_normalize_image


def image_fixture() -> ValidatedImage:
    buffer = io.BytesIO()
    Image.new("RGB", (320, 320), "white").save(buffer, format="PNG")
    return validate_and_normalize_image(buffer.getvalue())
