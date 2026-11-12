from pathlib import Path

import pytest

from echowave_inference.config import ConfigError, Settings

KEY = "k" * 20


def test_environment_variables_win_over_the_env_file(tmp_path: Path) -> None:
    env_file = tmp_path / ".env"
    env_file.write_text("# comment\nECHOWAVE_SERVICE_KEY=from-file-0123456789\nECHOWAVE_PORT=9000\nECHOWAVE_MC_SAMPLES=5\n")
    settings = Settings.from_env({"ECHOWAVE_PORT": "9100"}, env_file)
    assert settings.service_key == "from-file-0123456789"
    assert (settings.port, settings.mc_samples, settings.device, settings.host) == (9100, 5, "auto", "127.0.0.1")


@pytest.mark.parametrize("key", ["", "change-me", "too-short"])
def test_missing_placeholder_or_short_keys_are_refused(tmp_path: Path, key: str) -> None:
    with pytest.raises(ConfigError, match="ECHOWAVE_SERVICE_KEY"):
        Settings.from_env({"ECHOWAVE_SERVICE_KEY": key}, tmp_path / "missing.env")


def test_invalid_values_name_the_variable(tmp_path: Path) -> None:
    with pytest.raises(ConfigError, match="ECHOWAVE_PORT"):
        Settings.from_env({"ECHOWAVE_SERVICE_KEY": KEY, "ECHOWAVE_PORT": "eighty"}, tmp_path / "missing.env")
    with pytest.raises(ConfigError, match="ECHOWAVE_DEVICE"):
        Settings.from_env({"ECHOWAVE_SERVICE_KEY": KEY, "ECHOWAVE_DEVICE": "tpu"}, tmp_path / "missing.env")


def test_the_key_never_appears_in_repr() -> None:
    assert KEY not in repr(Settings(service_key=KEY))
