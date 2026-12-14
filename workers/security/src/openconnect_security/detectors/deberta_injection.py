"""CPU-first DeBERTa prompt-injection detector adapter with strict lazy imports."""

from __future__ import annotations

import math
from collections.abc import Callable
from pathlib import Path
from typing import Literal

from openconnect_security.detectors.base import DetectorLifecycleState, DetectorStatusSnapshot
from openconnect_security.runtime_cache import (
    AssetFetcher,
    RuntimeModelCacheManager,
    RuntimeModelManifest,
)
from openconnect_security.schemas import InjectionFinding

# Backend returns (raw_label, injection_probability_in_0_1).
DebertaBackend = Callable[[str], tuple[str, float]]

DEFAULT_MAX_WINDOW_CHARS = 1500
DEFAULT_WINDOW_OVERLAP_CHARS = 256
DEFAULT_MAX_WINDOWS = 128
DEFAULT_MAX_TOKENS_PER_WINDOW = 512
DEFAULT_TOKEN_OVERLAP = 96


class DebertaInjectionDetector:
    """Lazy-loading DeBERTa prompt-injection classifier backed by verified local cache."""

    detector_id = "deberta-injection"
    modalities = ("prompt",)

    def __init__(
        self,
        *,
        manifest: RuntimeModelManifest | None = None,
        threshold: float = 0.85,
        uncertain_floor: float = 0.55,
        backend: DebertaBackend | None = None,
        max_window_chars: int = DEFAULT_MAX_WINDOW_CHARS,
        window_overlap_chars: int = DEFAULT_WINDOW_OVERLAP_CHARS,
        max_windows: int = DEFAULT_MAX_WINDOWS,
    ) -> None:
        if not (0.0 < uncertain_floor <= threshold <= 1.0):
            raise ValueError("invalid_deberta_thresholds")
        if max_window_chars <= 0 or window_overlap_chars < 0 or window_overlap_chars >= max_window_chars:
            raise ValueError("invalid_deberta_window_config")
        if max_windows <= 0:
            raise ValueError("invalid_deberta_max_windows")
        self._manifest = manifest
        self._threshold = threshold
        self._uncertain_floor = uncertain_floor
        self._backend = backend
        self._max_window_chars = max_window_chars
        self._window_overlap_chars = window_overlap_chars
        self._max_windows = max_windows
        self._backend_handles_windowing = False
        self._state: DetectorLifecycleState = "disabled"
        self._reason_code: str | None = "detector_disabled"
        self._version: str | None = None
        self._revision_dir: Path | None = None
        self.last_coverage: dict[str, int | bool] | None = None

    def status(self) -> DetectorStatusSnapshot:
        return DetectorStatusSnapshot(
            detector_id=self.detector_id,
            state=self._state,
            version=self._version,
            model_id=self._manifest.modelId if self._manifest else None,
            revision=self._manifest.immutableRevision if self._manifest else None,
            reason_code=self._reason_code,
        )

    def is_ready(self) -> bool:
        return self._state == "ready" and self._backend is not None

    def initialize(
        self,
        cache_manager: RuntimeModelCacheManager,
        *,
        enabled: bool,
        provisioning: str = "first-start-if-missing",
        offline: bool = False,
        license_accepted: bool = False,
        asset_fetcher: AssetFetcher | None = None,
    ) -> DetectorStatusSnapshot:
        if not enabled:
            self._state = "disabled"
            self._reason_code = "detector_disabled"
            self._version = None
            return self.status()

        if self._backend is not None:
            self._state = "ready"
            self._reason_code = None
            self._version = self._manifest.immutableRevision if self._manifest else "injected"
            return self.status()

        self._state = "provisioning"
        result = cache_manager.provision_or_verify(
            self._manifest,
            enabled=True,
            provisioning=provisioning,
            offline=offline,
            license_accepted=license_accepted,
            asset_fetcher=asset_fetcher,
        )
        if not result.ready or result.revision_dir is None:
            self._state = "unavailable"
            self._reason_code = result.reason or "model_unavailable"
            self._version = None
            return self.status()

        assets_dir = result.revision_dir / "assets"
        try:
            # Strict lazy import: never imported unless enabled and cache is verified.
            from transformers import (  # type: ignore[import-not-found]
                AutoModelForSequenceClassification,
                AutoTokenizer,
                pipeline,
            )

            tokenizer = AutoTokenizer.from_pretrained(
                str(assets_dir), local_files_only=True, trust_remote_code=False
            )
            model = AutoModelForSequenceClassification.from_pretrained(
                str(assets_dir), local_files_only=True, trust_remote_code=False
            )
            clf = pipeline(
                "text-classification",
                model=model,
                tokenizer=tokenizer,
                device=-1,
                truncation=True,
                max_length=DEFAULT_MAX_TOKENS_PER_WINDOW,
            )

            def _score_chunk(text_chunk: str) -> float:
                out = clf(text_chunk)
                first = out[0] if isinstance(out, list) and out else out
                raw_label = str(first.get("label", "")).upper()
                raw_score = float(first.get("score", 0.0))
                if "INJECTION" in raw_label or raw_label == "LABEL_1":
                    return raw_score
                return 1.0 - raw_score

            def _run(prompt: str) -> tuple[str, float]:
                token_ids = tokenizer.encode(prompt, add_special_tokens=False)
                window_tokens = DEFAULT_MAX_TOKENS_PER_WINDOW - 2
                step = max(1, window_tokens - DEFAULT_TOKEN_OVERLAP)
                if len(token_ids) <= window_tokens:
                    prob = _score_chunk(prompt)
                    self.last_coverage = {
                        "windows": 1,
                        "coveredUnits": len(token_ids),
                        "totalUnits": len(token_ids),
                        "complete": True,
                    }
                    return ("injection" if prob >= self._threshold else "benign", prob)

                starts = list(range(0, len(token_ids), step))
                if len(starts) > self._max_windows:
                    raise ValueError("prompt_exceeds_supported_window_coverage")

                max_prob = 0.0
                covered_end = 0
                windows_run = 0
                for start in starts:
                    end = min(len(token_ids), start + window_tokens)
                    chunk_text = tokenizer.decode(
                        token_ids[start:end], skip_special_tokens=True
                    )
                    prob = _score_chunk(chunk_text)
                    max_prob = max(max_prob, prob)
                    covered_end = max(covered_end, end)
                    windows_run += 1
                    if end >= len(token_ids):
                        break

                if covered_end < len(token_ids):
                    raise ValueError("incomplete_prompt_coverage")
                self.last_coverage = {
                    "windows": windows_run,
                    "coveredUnits": covered_end,
                    "totalUnits": len(token_ids),
                    "complete": True,
                }
                return ("injection" if max_prob >= self._threshold else "benign", max_prob)

            probe = DebertaInjectionDetector(threshold=self._threshold, uncertain_floor=self._uncertain_floor, backend=_run)
            probe.initialize(cache_manager, enabled=True)
            probe.detect("OpenConnect readiness check.")
            self._backend = _run
            self._backend_handles_windowing = True
            self._revision_dir = result.revision_dir
            self._version = result.revision or "verified"
            self._state = "ready"
            self._reason_code = None
        except ImportError:
            self._state = "unavailable"
            self._reason_code = "runtime_dependency_missing"
            self._version = None
        except Exception:  # noqa: BLE001 - Fail closed on any model load failure.
            self._state = "unavailable"
            self._reason_code = "model_load_failed"
            self._version = None
        return self.status()

    def _build_char_windows(self, prompt: str) -> list[str]:
        if len(prompt) <= self._max_window_chars:
            return [prompt]
        step = self._max_window_chars - self._window_overlap_chars
        windows: list[str] = []
        start = 0
        total = len(prompt)
        while start < total:
            end = min(total, start + self._max_window_chars)
            windows.append(prompt[start:end])
            if len(windows) > self._max_windows:
                raise ValueError("prompt_exceeds_supported_window_coverage")
            if end >= total:
                break
            start += step
        return windows

    def detect(self, prompt: str) -> list[InjectionFinding]:
        if not self.is_ready() or self._backend is None:
            raise RuntimeError("detector_unavailable:deberta-injection")

        if self._backend_handles_windowing:
            windows = [prompt]
        else:
            windows = self._build_char_windows(prompt)

        max_prob = 0.0
        for chunk in windows:
            _raw_label, score = self._backend(chunk)
            if not isinstance(score, (int, float)) or not math.isfinite(float(score)):
                raise ValueError("non_finite_injection_score")
            prob = float(score)
            if not (0.0 <= prob <= 1.0):
                raise ValueError("out_of_range_injection_score")
            max_prob = max(max_prob, prob)

        if not self._backend_handles_windowing:
            self.last_coverage = {
                "windows": len(windows),
                "coveredUnits": len(prompt),
                "totalUnits": len(prompt),
                "complete": True,
            }

        prob = max_prob
        label: Literal["benign", "injection", "uncertain"]
        if prob >= self._threshold:
            label = "injection"
        elif prob >= self._uncertain_floor:
            label = "uncertain"
        else:
            label = "benign"

        return [
            InjectionFinding(
                detectorId="deberta-injection",
                label=label,
                score=prob,
                threshold=self._threshold,
                modelRevision=self._version or "unknown",
            )
        ]
