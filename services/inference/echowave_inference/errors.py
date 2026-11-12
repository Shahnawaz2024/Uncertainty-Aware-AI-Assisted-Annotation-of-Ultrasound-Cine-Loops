"""Errors returned as {code, message, details}, the same shape the API uses (LLD 10.3)."""

from typing import Any


class ServiceError(Exception):
    """An error the caller receives as JSON with an HTTP status."""

    def __init__(self, status: int, code: str, message: str, **details: Any) -> None:
        super().__init__(message)
        self.status = status
        self.code = code
        self.message = message
        self.details = details

    def body(self) -> dict[str, Any]:
        return {"code": self.code, "message": self.message, "details": self.details}


def invalid(message: str, **details: Any) -> ServiceError:
    """422: the request arrived intact but its content breaks a rule."""
    return ServiceError(422, "invalid_request", message, **details)
