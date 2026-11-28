"""Service settings, read from ECHOWAVE_* environment variables and services/inference/.env."""

import os
from collections.abc import Callable, Mapping
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

SERVICE_DIR = Path(__file__).resolve().parents[1]
REPO_ROOT = SERVICE_DIR.parents[1]
ENV_FILE = SERVICE_DIR / ".env"
DEFAULT_MODEL_PATH = REPO_ROOT / "models" / "camus_unet.pt"
PLACEHOLDER_KEY = "change-me"
MIN_KEY_LENGTH = 16
DEVICES = ("auto", "cuda", "mps", "cpu")


class ConfigError(ValueError):
    """A setting is missing or invalid; the message names it and says how to fix it."""


@dataclass(frozen=True)
class Settings:
    service_key: str = field(default="", repr=False)
    model_path: Path = DEFAULT_MODEL_PATH
    model_id: str = "camus-unet"
    mc_samples: int = 10
    seed: int = 0
    device: str = "auto"
    host: str = "127.0.0.1"
    port: int = 8000
    temporal_propagation: bool = True

    def __post_init__(self) -> None:
        if not self.service_key or self.service_key == PLACEHOLDER_KEY:
            raise ConfigError(
                f"ECHOWAVE_SERVICE_KEY is not set. Copy {SERVICE_DIR / '.env.example'} to {ENV_FILE} and set a key."
            )
        if len(self.service_key) < MIN_KEY_LENGTH:
            raise ConfigError(f"ECHOWAVE_SERVICE_KEY must be at least {MIN_KEY_LENGTH} characters long.")
        if self.mc_samples < 1:
            raise ConfigError("ECHOWAVE_MC_SAMPLES must be at least 1.")
        if self.device not in DEVICES:
            raise ConfigError(f"ECHOWAVE_DEVICE must be one of: {', '.join(DEVICES)}.")

    @classmethod
    def from_env(cls, environ: Mapping[str, str] | None = None, env_file: Path = ENV_FILE) -> "Settings":
        """Read the settings; environment variables win over the .env file, and empty values count as unset."""
        values = {**read_env_file(env_file), **(os.environ if environ is None else environ)}
        kwargs: dict[str, Any] = {}
        for name, (attribute, convert) in _ENV_FIELDS.items():
            raw = values.get(name, "").strip()
            if not raw:
                continue
            try:
                kwargs[attribute] = convert(raw)
            except ValueError as error:
                raise ConfigError(f"{name} has an invalid value: {raw!r}") from error
        return cls(**kwargs)


def parse_bool(value: str) -> bool:
    if value.lower() in ("true", "1"):
        return True
    if value.lower() in ("false", "0"):
        return False
    raise ValueError("Expected true or false")


_ENV_FIELDS: dict[str, tuple[str, Callable[[str], Any]]] = {
    "ECHOWAVE_SERVICE_KEY": ("service_key", str),
    "ECHOWAVE_MODEL_PATH": ("model_path", lambda value: Path(value).expanduser()),
    "ECHOWAVE_MODEL_ID": ("model_id", str),
    "ECHOWAVE_MC_SAMPLES": ("mc_samples", int),
    "ECHOWAVE_SEED": ("seed", int),
    "ECHOWAVE_DEVICE": ("device", str.lower),
    "ECHOWAVE_HOST": ("host", str),
    "ECHOWAVE_PORT": ("port", int),
    "ECHOWAVE_TEMPORAL_PROPAGATION": ("temporal_propagation", parse_bool),
}


def read_env_file(path: Path = ENV_FILE) -> dict[str, str]:
    """Parse KEY=VALUE lines, skipping blanks and # comments. A missing file gives no values."""
    values: dict[str, str] = {}
    if not path.is_file():
        return values
    for line in path.read_text().splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        values[key.strip()] = value.strip().strip("'\"")
    return values
