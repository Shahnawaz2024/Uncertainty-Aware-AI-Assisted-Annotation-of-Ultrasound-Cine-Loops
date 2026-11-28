"""Start the inference service:

    python -m echowave_inference

Settings come from ECHOWAVE_* environment variables and services/inference/.env (see .env.example).
"""

import logging
import sys

import uvicorn

from echowave_inference.app import create_app
from echowave_inference.config import ConfigError, Settings


def main() -> None:
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s %(message)s")
    try:
        settings = Settings.from_env()
    except ConfigError as error:
        sys.exit(f"Configuration error: {error}")
    if not settings.model_path.is_file():
        sys.exit(f"Model file not found: {settings.model_path}. Train one or set ECHOWAVE_MODEL_PATH.")
    # The middleware logs every request with its request id, so uvicorn's access log is off.
    uvicorn.run(create_app(settings), host=settings.host, port=settings.port, access_log=False)


if __name__ == "__main__":
    main()
