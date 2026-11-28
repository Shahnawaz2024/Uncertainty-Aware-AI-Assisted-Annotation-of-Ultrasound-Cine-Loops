from collections.abc import Iterator
from pathlib import Path

import pytest
from fastapi.testclient import TestClient

from echowave_inference.app import create_app
from echowave_inference.config import Settings
from service_helpers import HEADERS, KEY, FakeEngine


@pytest.fixture
def engine() -> FakeEngine:
    return FakeEngine()


@pytest.fixture
def client(engine: FakeEngine, tmp_path: Path) -> Iterator[TestClient]:
    """The app with the stand-in engine, so no model file or dataset is needed."""
    settings = Settings(service_key=KEY, model_path=tmp_path / "unused.pt", temporal_propagation=False)
    with TestClient(create_app(settings, engine_factory=lambda _: engine), headers=HEADERS) as test_client:
        yield test_client
