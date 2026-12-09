"""HTTP endpoints of the inference service (LLD 10.2).

GET /v1/health      model, version, device, ready
POST /v1/propagate  an interval's frames and trusted masks in; a mask, U and A per frame out
POST /v1/decode     a NIfTI or video (MP4, MPEG, AVI) cine loop in; its frames as PNG and its frame rate out
POST /v1/change-scores  a loop's frames in; each frame's motion, appearance change and change score out (brief M7)
GET /v1/progress/{request_id}  which frames of a propagate request are done so far (queued, running or finished)

Every request needs the X-Service-Key header. X-Request-Id is logged and echoed back. Propagate, decode and
change-scores run one at a time; requests that arrive meanwhile wait their turn.
"""

import asyncio
import base64
import hmac
import logging
import threading
import time
import uuid
from collections import OrderedDict
from collections.abc import AsyncIterator, Awaitable, Callable
from contextlib import asynccontextmanager
from typing import Annotated, Literal

import numpy as np
from fastapi import FastAPI, File, Form, Request, Response, UploadFile
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from numpy.typing import NDArray
from pydantic import BaseModel, ConfigDict, ValidationError
from starlette.concurrency import run_in_threadpool

from echowave_inference import __version__
from echowave_inference.change import SIZE, WEIGHTS, change_scores
from echowave_inference.config import Settings
from echowave_inference.engine import STRUCTURE_LABELS, UNET_CLASSES, Engine, UNetEngine
from echowave_inference.errors import ServiceError, invalid
from echowave_inference.images import MAX_FRAMES, MIN_FRAMES, check_mask, decode_nifti, decode_png, encode_frames, mask_png, size
from echowave_inference.quality import contour_uncertainty
from echowave_inference.temporal import bidirectional_masks, fuse_masks, fuse_one_sided, one_sided_masks
from echowave_inference.video import decode_video, is_video

log = logging.getLogger("echowave_inference")

KEY_HEADER = "X-Service-Key"
REQUEST_ID_HEADER = "X-Request-Id"

Structure = Literal["LVCavity", "Myocardium", "LeftAtrium"]


class PropagateParams(BaseModel):
    """The JSON `params` part of POST /v1/propagate."""

    model_config = ConfigDict(protected_namespaces=())

    start: int
    end: int
    target_structure: Structure
    model_id: str
    trusted_indices: list[int]  # frame indices of the `masks` parts, in the same order; start or end (or both) among them


class FrameResult(BaseModel):
    index: int
    trusted: bool  # True: the caller's mask, returned byte for byte
    mask_png: str  # base64 PNG: 0 background, 255 structure
    area: int  # structure pixels in the mask
    uncertainty: float | None  # U in [0, 1]; None for trusted frames and empty masks
    agreement: float | None  # Dice of the two tracks; one-sided frames: Dice of the track and the U-Net mask; None without tracking


class PropagateResponse(BaseModel):
    model_config = ConfigDict(protected_namespaces=())

    request_id: str
    model_id: str
    model_version: str
    device: str
    method: str  # "independent", "bidirectional-optical-flow-unet" or, with an untrusted end, "one-sided-optical-flow-unet"
    target_structure: Structure
    start: int
    end: int
    seconds: float
    frames: list[FrameResult]


class Progress(BaseModel):
    """GET /v1/progress/{request_id}: the frames of a propagate request finished so far, in the order they finished."""

    request_id: str
    state: Literal["queued", "running", "finished", "failed"]
    start: int
    end: int
    frames_total: int  # the untrusted frames the request segments
    frames_done: list[int]


class ProgressBoard:
    """The progress of the latest propagate requests, written by the worker thread and read by GET /v1/progress."""

    KEEP = 32

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._entries: OrderedDict[str, Progress] = OrderedDict()

    def open(self, request_id: str, start: int, end: int, total: int) -> None:
        with self._lock:
            self._entries[request_id] = Progress(request_id=request_id, state="queued", start=start, end=end,
                                                 frames_total=total, frames_done=[])
            self._entries.move_to_end(request_id)
            while len(self._entries) > self.KEEP:
                self._entries.popitem(last=False)

    def update(self, request_id: str, state: str | None = None, frame: int | None = None) -> None:
        with self._lock:
            entry = self._entries.get(request_id)
            if entry is None:
                return
            changes: dict = {}
            if state is not None:
                changes["state"] = state
            if frame is not None:
                changes["frames_done"] = [*entry.frames_done, frame]
            self._entries[request_id] = entry.model_copy(update=changes)

    def get(self, request_id: str) -> Progress | None:
        with self._lock:
            return self._entries.get(request_id)


class Health(BaseModel):
    model_config = ConfigDict(protected_namespaces=())

    model_id: str
    model_version: str
    device: str
    ready: bool
    busy: bool


class DecodedFrame(BaseModel):
    index: int
    png: str  # base64 8-bit grayscale PNG


class DecodeResponse(BaseModel):
    request_id: str
    frame_count: int
    width: int
    height: int
    frame_rate: float | None  # frames per second stated by a video; None for NIfTI, which has none
    frames: list[DecodedFrame]


TrustedMasks = dict[int, tuple[bytes, NDArray[np.uint8]]]


class FrameChange(BaseModel):
    index: int
    motion: float
    appearance: float
    score: float


class ChangeScoresResponse(BaseModel):
    request_id: str
    frame_count: int
    size: int
    weights: dict[str, float]
    seconds: float
    frames: list[FrameChange]


def decode_loop(frame_data: list[bytes]) -> list[NDArray[np.uint8]]:
    """The frames of one loop, in order: 2 to 300 grayscale PNG files of one size."""
    if not MIN_FRAMES <= len(frame_data) <= MAX_FRAMES:
        raise invalid(f"A cine loop has {MIN_FRAMES} to {MAX_FRAMES} frames; {len(frame_data)} were sent.")
    images = [decode_png(data, f"Frame {index}") for index, data in enumerate(frame_data)]
    for index, image in enumerate(images):
        if image.shape != images[0].shape:
            raise invalid(f"Frame {index} is {size(image.shape)}, but frame 0 is {size(images[0].shape)}.")
    return images


def b64(data: bytes) -> str:
    return base64.b64encode(data).decode("ascii")


def key_matches(provided: str | None, expected: str) -> bool:
    return provided is not None and hmac.compare_digest(provided.encode(), expected.encode())


def error_response(error: ServiceError) -> JSONResponse:
    return JSONResponse(status_code=error.status, content=error.body())


def parse_params(raw: str) -> PropagateParams:
    try:
        return PropagateParams.model_validate_json(raw)
    except ValidationError as error:
        problems = [{"field": ".".join(str(part) for part in e["loc"]), "problem": e["msg"]} for e in error.errors()]
        raise invalid("The params part is not valid.", errors=problems) from error


def check_interval(params: PropagateParams, frame_count: int, mask_count: int) -> None:
    """The interval's frames are all present and at least one of its ends is trusted. Both ends are trusted between
    two anchors; at the loop's first or last frame only the end at the anchor is (DECISIONS 36)."""
    start, end, trusted = params.start, params.end, params.trusted_indices
    if start < 0 or end <= start:
        raise invalid("The interval needs 0 <= start < end.", start=start, end=end)
    if frame_count != end - start + 1:
        raise invalid(f"Frames {start} to {end} are {end - start + 1} frames, but {frame_count} were sent.")
    if len(set(trusted)) != len(trusted):
        raise invalid("trusted_indices lists a frame more than once.")
    outside = [index for index in trusted if not start <= index <= end]
    if outside:
        raise invalid(f"Trusted frames must lie between {start} and {end}.", outside=outside)
    if start not in trusted and end not in trusted:
        raise invalid("The first or the last frame of the interval must be trusted.", start=start, end=end)
    if mask_count != len(trusted):
        raise invalid(f"{len(trusted)} trusted frames were listed, but {mask_count} masks were sent.")


def decode_interval(
    params: PropagateParams, frame_data: list[bytes], mask_data: list[bytes]
) -> tuple[list[NDArray[np.uint8]], TrustedMasks]:
    images = [decode_png(data, f"Frame {params.start + offset}") for offset, data in enumerate(frame_data)]
    shape = images[0].shape
    for offset, image in enumerate(images):
        if image.shape != shape:
            raise invalid(f"Frame {params.start + offset} is {size(image.shape)}, but frame {params.start} is {size(shape)}.")
    trusted: TrustedMasks = {}
    for index, data in zip(params.trusted_indices, mask_data, strict=True):
        mask = decode_png(data, f"The mask of frame {index}")
        check_mask(mask, shape, f"The mask of frame {index}")
        trusted[index] = (data, mask)
    return images, trusted


def segment_interval(
    engine: Engine, params: PropagateParams, images: list[NDArray[np.uint8]], trusted: TrustedMasks,
    temporal: bool = False, on_frame: Callable[[int], None] | None = None,
) -> list[FrameResult]:
    """Trusted frames come back unchanged; every other frame is segmented and scored, in frame order, and reported to
    `on_frame` as soon as it is done. Between trusted frames both tracks are fused with the U-Net; before the first
    trusted frame or after the last one, the single track is."""
    label = STRUCTURE_LABELS[params.target_structure]
    local = {index - params.start: mask for index, (_, mask) in trusted.items()}
    tracks = bidirectional_masks(images, local) if temporal and len(local) >= 2 else {}
    edges = one_sided_masks(images, local) if temporal else {}
    results = []
    for offset, image in enumerate(images):
        index = params.start + offset
        if index in trusted:
            data, mask = trusted[index]
            results.append(
                FrameResult(index=index, trusted=True, mask_png=b64(data), area=int(np.count_nonzero(mask)),
                            uncertainty=None, agreement=None)
            )
            continue
        segmentation = engine.segment(image, label)
        if segmentation.mask.shape != image.shape:
            raise RuntimeError(f"the model returned a {size(segmentation.mask.shape)} mask for a {size(image.shape)} frame")
        mask, uncertainty, agreement = segmentation.mask, segmentation.uncertainty, None
        if offset in tracks or offset in edges:
            if offset in tracks:
                forward, backward = tracks[offset]
                mask, agreement = fuse_masks(forward, backward, mask)
            else:
                mask, agreement = fuse_one_sided(edges[offset], mask)
            if segmentation.entropy is not None:
                uncertainty = contour_uncertainty(segmentation.entropy, mask, UNET_CLASSES)
        results.append(FrameResult(index=index, trusted=False, mask_png=b64(mask_png(mask)),
                                   area=int(np.count_nonzero(mask)), uncertainty=uncertainty, agreement=agreement))
        if on_frame is not None:
            on_frame(index)
    return results


def method_name(temporal: bool, params: PropagateParams, independent: str) -> str:
    if not temporal:
        return independent
    one_sided = params.start not in params.trusted_indices or params.end not in params.trusted_indices
    return "one-sided-optical-flow-unet" if one_sided else "bidirectional-optical-flow-unet"


def create_app(settings: Settings, engine_factory: Callable[[Settings], Engine] = UNetEngine.from_settings) -> FastAPI:
    """Build the app. The model loads once at start-up, through `engine_factory`."""

    @asynccontextmanager
    async def lifespan(app: FastAPI) -> AsyncIterator[None]:
        started = time.perf_counter()
        engine = await run_in_threadpool(engine_factory, settings)
        app.state.engine = engine
        app.state.lock = asyncio.Lock()
        app.state.progress = ProgressBoard()
        log.info(
            "model ready: model=%s version=%s device=%s load_seconds=%.2f",
            engine.model_id, engine.model_version, engine.device, time.perf_counter() - started,
        )
        yield

    app = FastAPI(title="EchoWave inference service", version=__version__, lifespan=lifespan, docs_url=None, redoc_url=None)

    @app.middleware("http")
    async def request_context(request: Request, call_next: Callable[[Request], Awaitable[Response]]) -> Response:
        request_id = request.headers.get(REQUEST_ID_HEADER) or uuid.uuid4().hex
        request.state.request_id = request_id
        started = time.perf_counter()
        response: Response
        if not key_matches(request.headers.get(KEY_HEADER), settings.service_key):
            response = error_response(ServiceError(401, "unauthorized", f"Missing or wrong {KEY_HEADER} header."))
        else:
            try:
                response = await call_next(request)
            except Exception:
                log.exception("request_id=%s unhandled error", request_id)
                response = error_response(
                    ServiceError(500, "internal_error", "The inference service failed. Its log has the details under this request id.")
                )
        response.headers[REQUEST_ID_HEADER] = request_id
        log.info(
            "request_id=%s %s %s status=%d seconds=%.3f",
            request_id, request.method, request.url.path, response.status_code, time.perf_counter() - started,
        )
        return response

    @app.exception_handler(ServiceError)
    async def on_service_error(request: Request, error: ServiceError) -> JSONResponse:
        log.warning("request_id=%s %s: %s", getattr(request.state, "request_id", "-"), error.code, error.message)
        return error_response(error)

    @app.exception_handler(RequestValidationError)
    async def on_malformed_request(request: Request, error: RequestValidationError) -> JSONResponse:
        problems = [{"field": ".".join(str(part) for part in e.get("loc", ())), "problem": e.get("msg", "")} for e in error.errors()]
        return await on_service_error(request, invalid("The request is missing parts or has parts of the wrong type.", errors=problems))

    @app.get("/v1/health")
    async def health(request: Request) -> Health:
        engine: Engine | None = getattr(request.app.state, "engine", None)
        if engine is None:
            return Health(model_id=settings.model_id, model_version="", device="", ready=False, busy=False)
        lock: asyncio.Lock = request.app.state.lock
        return Health(model_id=engine.model_id, model_version=engine.model_version, device=engine.device, ready=True, busy=lock.locked())

    @app.post("/v1/propagate")
    async def propagate(
        request: Request,
        params: Annotated[str, Form(description="JSON: start, end, target_structure, model_id, trusted_indices")],
        frames: Annotated[list[UploadFile], File(description="Frames start to end, in order: 8-bit grayscale PNG")],
        masks: Annotated[list[UploadFile], File(description="Trusted masks in the order of trusted_indices: 0/255 PNG")],
    ) -> PropagateResponse:
        engine: Engine = request.app.state.engine
        parsed = parse_params(params)
        if parsed.model_id != engine.model_id:
            raise ServiceError(
                409, "model_mismatch", f"This service runs model '{engine.model_id}', not '{parsed.model_id}'.", loaded=engine.model_id
            )
        check_interval(parsed, len(frames), len(masks))
        frame_data = [await upload.read() for upload in frames]
        mask_data = [await upload.read() for upload in masks]
        images, trusted = await run_in_threadpool(decode_interval, parsed, frame_data, mask_data)
        board: ProgressBoard = request.app.state.progress
        request_id = request.state.request_id
        board.open(request_id, parsed.start, parsed.end, len(images) - len(trusted))
        async with request.app.state.lock:
            board.update(request_id, state="running")
            started = time.perf_counter()
            try:
                results = await run_in_threadpool(segment_interval, engine, parsed, images, trusted, settings.temporal_propagation,
                                                  lambda index: board.update(request_id, frame=index))
            except BaseException:
                board.update(request_id, state="failed")
                raise
            board.update(request_id, state="finished")
            seconds = time.perf_counter() - started
        log.info(
            "propagate request_id=%s model=%s version=%s device=%s structure=%s interval=%d-%d frames=%d seconds=%.3f",
            request.state.request_id, engine.model_id, engine.model_version, engine.device,
            parsed.target_structure, parsed.start, parsed.end, len(results), seconds,
        )
        return PropagateResponse(
            request_id=request.state.request_id, model_id=engine.model_id, model_version=engine.model_version,
            device=engine.device, method=method_name(settings.temporal_propagation, parsed, engine.method),
            target_structure=parsed.target_structure,
            start=parsed.start, end=parsed.end, seconds=round(seconds, 3), frames=results,
        )

    @app.get("/v1/progress/{request_id}")
    async def progress(request: Request, request_id: str) -> Progress:
        """Cheap and lock-free, so it answers while a propagate request is running."""
        entry = request.app.state.progress.get(request_id)
        if entry is None:
            raise ServiceError(404, "not_found", f"No propagate request {request_id} is known (only the latest {ProgressBoard.KEEP} are kept).")
        return entry

    @app.post("/v1/decode")
    async def decode(
        request: Request,
        file: Annotated[UploadFile, File(description="A cine loop: NIfTI (.nii, .nii.gz) or video (.mp4, .mpg, .mpeg, .avi)")],
    ) -> DecodeResponse:
        data = await file.read()
        name = file.filename or "The upload"
        async with request.app.state.lock:
            started = time.perf_counter()
            if is_video(name):
                frames, frame_rate = await run_in_threadpool(decode_video, data, name)
            else:
                frames, frame_rate = await run_in_threadpool(decode_nifti, data, name), None
            pngs = await run_in_threadpool(encode_frames, frames)
            seconds = time.perf_counter() - started
        count, height, width = frames.shape
        log.info("decode request_id=%s file=%r frames=%d size=%dx%d fps=%s seconds=%.3f",
                 request.state.request_id, name, count, width, height, frame_rate, seconds)
        return DecodeResponse(
            request_id=request.state.request_id, frame_count=count, width=width, height=height, frame_rate=frame_rate,
            frames=[DecodedFrame(index=index, png=b64(png)) for index, png in enumerate(pngs)],
        )

    @app.post("/v1/change-scores")
    async def change(
        request: Request,
        frames: Annotated[list[UploadFile], File(description="Every frame of the loop, in order: 8-bit grayscale PNG")],
    ) -> ChangeScoresResponse:
        frame_data = [await upload.read() for upload in frames]
        images = await run_in_threadpool(decode_loop, frame_data)
        async with request.app.state.lock:
            started = time.perf_counter()
            result = await run_in_threadpool(change_scores, images)
            seconds = time.perf_counter() - started
        log.info("change-scores request_id=%s frames=%d size=%s seconds=%.3f",
                 request.state.request_id, len(images), size(images[0].shape), seconds)
        return ChangeScoresResponse(
            request_id=request.state.request_id, frame_count=len(images), size=SIZE, weights=WEIGHTS, seconds=round(seconds, 3),
            frames=[
                FrameChange(index=index, motion=float(result.motion[index]), appearance=float(result.appearance[index]),
                            score=float(result.score[index]))
                for index in range(len(images))
            ],
        )

    return app
