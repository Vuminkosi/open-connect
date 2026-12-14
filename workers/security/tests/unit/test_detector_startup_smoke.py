"""Readiness requires executing the loaded detector, not just constructing it."""

import sys
from types import SimpleNamespace

import pytest

from openconnect_security.detectors.deberta_injection import DebertaInjectionDetector
from openconnect_security.detectors.gliner_pii import GlinerPiiDetector
from openconnect_security.detectors.paddle_ocr import PaddleOcrDetector
from openconnect_security.detectors.yunet import YuNetFaceDetector


@pytest.mark.parametrize("fails", [False, True])
def test_loaded_gliner_is_not_ready_until_smoke_inference_succeeds(monkeypatch, tmp_path, fails):
    calls = []

    class Model:
        def predict_entities(self, text, labels, threshold):
            calls.append((text, labels, threshold))
            if fails:
                raise RuntimeError("model inference failed")
            return []

    class Runtime:
        @staticmethod
        def from_pretrained(*_args, **_kwargs):
            return Model()

    class Cache:
        def provision_or_verify(self, *_args, **_kwargs):
            return SimpleNamespace(ready=True, revision_dir=tmp_path, revision="verified")

    monkeypatch.setitem(sys.modules, "gliner", SimpleNamespace(GLiNER=Runtime))
    detector = GlinerPiiDetector()
    status = detector.initialize(Cache(), enabled=True)

    assert len(calls) == 1
    assert detector.is_ready() is not fails
    assert status.state == ("unavailable" if fails else "ready")
    if fails:
        assert status.reason_code == "model_load_failed"
        assert detector.initialize(Cache(), enabled=True).state == "unavailable"


@pytest.mark.parametrize("kind", ["deberta", "paddle", "yunet"])
@pytest.mark.parametrize("fails", [False, True])
def test_loaded_detector_runs_smoke_before_ready(monkeypatch, tmp_path, kind, fails):
    calls = []

    def infer(*_args, **_kwargs):
        calls.append(kind)
        if fails:
            raise RuntimeError("model inference failed")
        if kind == "deberta":
            return [{"label": "SAFE", "score": 0.9}]
        if kind == "yunet":
            return None, None
        return []

    class Cache:
        def provision_or_verify(self, *_args, **_kwargs):
            return SimpleNamespace(ready=True, revision_dir=tmp_path, revision="verified")

    if kind == "deberta":
        tokenizer = SimpleNamespace(encode=lambda *_args, **_kwargs: [1, 2])
        transformers = SimpleNamespace(
            AutoTokenizer=SimpleNamespace(from_pretrained=lambda *_args, **_kwargs: tokenizer),
            AutoModelForSequenceClassification=SimpleNamespace(from_pretrained=lambda *_args, **_kwargs: object()),
            pipeline=lambda *_args, **_kwargs: infer,
        )
        monkeypatch.setitem(sys.modules, "transformers", transformers)
        detector = DebertaInjectionDetector()
    else:
        monkeypatch.setitem(sys.modules, "numpy", SimpleNamespace(array=lambda value: value))
        if kind == "paddle":
            monkeypatch.setitem(sys.modules, "paddleocr", SimpleNamespace(
                PaddleOCR=lambda **_kwargs: SimpleNamespace(ocr=infer)))
            detector = PaddleOcrDetector()
        else:
            instance = SimpleNamespace(setInputSize=lambda *_args: None, detect=infer)
            monkeypatch.setitem(sys.modules, "cv2", SimpleNamespace(
                FaceDetectorYN=SimpleNamespace(create=lambda *_args, **_kwargs: instance),
                COLOR_RGB2BGR=1, cvtColor=lambda image, _mode: image))
            manifest = SimpleNamespace(assets=[SimpleNamespace(relativePath="model.onnx")],
                                       modelId="fixture", immutableRevision="verified")
            detector = YuNetFaceDetector(manifest=manifest)

    status = detector.initialize(Cache(), enabled=True)
    assert calls == [kind]
    assert detector.is_ready() is not fails
    assert status.state == ("unavailable" if fails else "ready")
