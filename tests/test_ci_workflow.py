"""The CI workflow runs what the brief asks for (M6): .NET tests with PostgreSQL 16, pytest and pyright."""

from pathlib import Path
from typing import Any

import yaml

WORKFLOW = Path(__file__).resolve().parents[1] / ".github" / "workflows" / "ci.yml"


def load() -> dict[Any, Any]:
    return yaml.safe_load(WORKFLOW.read_text())


def commands(job: dict[str, Any]) -> str:
    return "\n".join(step.get("run", "") for step in job["steps"])


def test_ci_runs_on_push_and_pull_requests() -> None:
    workflow = load()
    triggers: dict[str, Any] = workflow["on"] if "on" in workflow else workflow[True]  # YAML 1.1 reads a bare `on` as true
    assert {"push", "pull_request"} <= set(triggers)


def test_the_backend_job_runs_every_database_test_against_postgresql_16() -> None:
    job = load()["jobs"]["backend"]
    assert job["services"]["postgres"]["image"].startswith("postgres:16")
    assert job["env"]["ECHOWAVE_REQUIRE_TEST_DB"] == "1", "database tests must fail, not skip, when the database is missing"
    assert "Database=echowave_test" in job["env"]["ECHOWAVE_TEST_DB"]
    assert "dotnet test backend/EchoWave.sln" in commands(job)


def test_the_python_job_runs_pytest_and_pyright_without_secrets_or_pushes() -> None:
    workflow = load()
    job = workflow["jobs"]["python"]
    assert "-m pytest" in commands(job) and "-m pyright" in commands(job)
    assert "download.pytorch.org/whl/cpu" in commands(job)
    text = WORKFLOW.read_text()
    assert "secrets." not in text and "git push" not in text
    assert workflow["permissions"] == {"contents": "read"}
