"""Sharing platform API v1, mounted on the local FastAPI app.

The desktop client talks only to the loopback routes registered here. Identity is taken from
the authenticated local account token (``auth.username``), never from request metadata.
"""
import asyncio
import base64
import binascii
import hashlib
import hmac
import io
import json
import logging
import os
import re
import secrets
import stat
import tempfile
import time
import unicodedata
import zipfile
from contextlib import suppress
from dataclasses import dataclass
from datetime import datetime, timezone
from enum import Enum
from pathlib import Path
from typing import Callable

from fastapi import FastAPI, HTTPException, Request
from fastapi.responses import JSONResponse, Response

# Validation limits from the API contract.
MAX_FILE_BYTES = 20_971_520
PART_SIZE = 192_000
MAX_JSON_BYTES = 200_000
MAX_RESPONSE_BYTES = 256 * 1024
MAX_TITLE_UNITS = 80
MAX_DESCRIPTION_UNITS = 500
MAX_FILENAME_UNITS = 180
MAX_QUERY_UNITS = 80
MAX_CURSOR_LENGTH = 512
MAX_LIST_LIMIT = 100
TICKET_TTL = 30 * 60.0
MAX_PENDING_UPLOADS = 32
MAX_PENDING_BYTES = 128 * 1024 * 1024
MAX_META_BYTES = 64 * 1024
RESOURCE_VERSION = 1

logger = logging.getLogger(__name__)

ID_PATTERN = re.compile(r'^[A-Za-z0-9_-]{1,80}$')
SHA256_PATTERN = re.compile(r'^[0-9a-fA-F]{64}$')
HASH_PATTERN = re.compile(r'^[0-9a-f]{64}$')
DOCUMENT_EXTENSIONS = ('.pdf', '.docx', '.pptx', '.xlsx', '.md', '.txt')
OFFICE_PARTS = {
    '.docx': 'word/document.xml',
    '.pptx': 'ppt/presentation.xml',
    '.xlsx': 'xl/workbook.xml',
}
RESERVED_NAMES = frozenset({
    'CON', 'PRN', 'AUX', 'NUL', 'CONIN$', 'CONOUT$',
    *(name + str(number) for name in ('COM', 'LPT') for number in range(0, 10)),
    'COM¹', 'COM²', 'COM³', 'LPT¹', 'LPT²', 'LPT³',
})
META_KEYS = frozenset({'kind', 'title', 'description', 'fileName', 'size', 'sha256'})
LOCAL_SPACE = 'local'
ACCOUNT_USERNAME_PATTERN = re.compile(r'[\w-]{1,32}')
RESOURCE_META_KEYS = frozenset({
    'v', 'id', 'space', 'owner', 'role', 'kind', 'title', 'description',
    'fileName', 'size', 'sha256', 'createdNs', 'createdAt',
})

MSG_LOGIN = '请先登录。'
MSG_FORBIDDEN = '当前账户没有执行此操作的权限。'


def _role_for(username: object) -> str | None:
    """Resolve the sharing role for a local account name.

    The built-in teacher keeps that role; every registered student account shares as a student.
    The returned role is independent of the account's display name.
    """
    if not isinstance(username, str) or not ACCOUNT_USERNAME_PATTERN.fullmatch(username):
        return None
    return 'teacher' if username == 'teacher' else 'student'
MSG_NOT_FOUND = '资源不存在或已撤回。'
MSG_INVALID = '请检查资源信息或文件格式。'
MSG_CONFLICT = '资源已变化，请刷新后重试。'
MSG_UPLOAD_INCOMPLETE = '上传尚未完成，请重新开始。'
MSG_HASH = '文件校验未通过，请重新上传。'
MSG_TOO_LARGE = '请求大小无效。'
MSG_RATE = '请求频繁，请稍后再试。'
MSG_STORAGE = '共享文件暂时不可用，请稍后重试。'


class _Invalid(ValueError):
    """A request failed contract validation."""


class _StorageError(Exception):
    """Local persistence failed; the same request may succeed when retried."""


class _CorruptResource(_StorageError):
    """Stored bytes no longer match the metadata recorded at publish time."""


class _LoadStatus(Enum):
    """Outcome of loading one stored resource pair during the startup scan."""

    OK = 'ok'
    CORRUPT = 'corrupt'
    UNREADABLE = 'unreadable'


def _units(value: object) -> int:
    """Length in UTF-16 code units, as the contract counts string lengths."""
    if not isinstance(value, str):
        raise _Invalid()
    try:
        raw = value.encode('utf-16-le')
    except UnicodeEncodeError:
        raise _Invalid() from None
    return len(raw) // 2


def _session_digest(token: bytes) -> str:
    # The raw bearer/session token is never stored with an upload ticket.
    return hashlib.sha256(b'finedu-sharing-session-v1:' + token).hexdigest()


def _format_time(ns: int) -> str:
    seconds, remainder = divmod(ns, 1_000_000_000)
    value = datetime.fromtimestamp(seconds, tz=timezone.utc).replace(microsecond=remainder // 1000)
    return value.strftime('%Y-%m-%dT%H:%M:%S.%fZ')


_HEADROOM_NS = 1_000_000_000


def _can_sort_later(created_ns: int) -> bool:
    """Whether a resource created at ``created_ns`` leaves room for a later one.

    Startup validation and publish use the same rule so a published resource
    is always accepted by the next startup.
    """
    try:
        _format_time(created_ns + _HEADROOM_NS)
    except (OverflowError, OSError, ValueError):
        return False
    return True


def _extension(name: str) -> str | None:
    dot = name.rfind('.')
    if dot <= 0:
        return None
    return name[dot:].lower()


def _valid_file_name(name: object) -> bool:
    if not isinstance(name, str):
        return False
    try:
        units = _units(name)
    except _Invalid:
        return False
    if not 1 <= units <= MAX_FILENAME_UNITS:
        return False
    if name in ('.', '..') or name[-1] in ' .':
        return False
    # Path separators, Windows-invalid characters and control characters.
    if any(ch in '<>:"/\\|?*' for ch in name):
        return False
    if any(ord(ch) < 32 or ord(ch) == 127 for ch in name):
        return False
    if any(unicodedata.category(ch) == 'Cf' for ch in name):
        return False
    dot = name.rfind('.')
    if dot <= 0 or dot == len(name) - 1:
        return False
    base = name[:dot]
    # Windows checks device names before the first dot, ignoring trailing spaces.
    device = name.split('.', 1)[0].rstrip(' ').upper()
    if device in RESERVED_NAMES or not base.strip(' .'):
        return False
    return True


def _valid_kind_extension(kind: str, name: str) -> bool:
    extension = _extension(name)
    if extension is None:
        return False
    if kind == 'skill':
        return extension == '.md'
    return kind == 'document' and extension in DOCUMENT_EXTENSIONS


def _json_object_pairs(pairs: list[tuple[str, object]]) -> dict:
    result: dict = {}
    for key, value in pairs:
        if key in result:
            raise _Invalid()
        result[key] = value
    return result


def _reject_constant(_value: str):
    raise _Invalid()


def _parse_json(raw: bytes) -> object:
    try:
        text = raw.decode('utf-8')
    except UnicodeDecodeError:
        raise _Invalid() from None
    try:
        return json.loads(text, object_pairs_hook=_json_object_pairs, parse_constant=_reject_constant)
    except (json.JSONDecodeError, ValueError, TypeError, RecursionError):
        raise _Invalid() from None


def _validate_metadata(payload: object) -> dict:
    if not isinstance(payload, dict) or set(payload) != META_KEYS:
        raise _Invalid()
    kind = payload['kind']
    if kind not in ('document', 'skill'):
        raise _Invalid()
    title = payload['title']
    if not isinstance(title, str):
        raise _Invalid()
    title = title.strip()
    if not 1 <= _units(title) <= MAX_TITLE_UNITS:
        raise _Invalid()
    description = payload['description']
    if not isinstance(description, str) or not 0 <= _units(description) <= MAX_DESCRIPTION_UNITS:
        raise _Invalid()
    file_name = payload['fileName']
    if not _valid_file_name(file_name) or not _valid_kind_extension(kind, file_name):
        raise _Invalid()
    size = payload['size']
    if type(size) is not int or not 1 <= size <= MAX_FILE_BYTES:
        raise _Invalid()
    sha256 = payload['sha256']
    if not isinstance(sha256, str) or not SHA256_PATTERN.fullmatch(sha256):
        raise _Invalid()
    return {
        'kind': kind,
        'title': title,
        'description': description,
        'fileName': file_name,
        'size': size,
        'sha256': sha256.lower(),
    }


def _valid_text_bytes(data: bytes) -> bool:
    if b'\x00' in data:
        return False
    try:
        data.decode('utf-8-sig')
    except UnicodeDecodeError:
        return False
    return True


def _valid_pdf(data: bytes) -> bool:
    return data.startswith(b'%PDF-') and b'%%EOF' in data[-4096:]


def _valid_office(extension: str, data: bytes) -> bool:
    required = OFFICE_PARTS[extension]
    try:
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            entries = archive.infolist()
            if len(entries) > 4096:
                return False
            if sum(entry.file_size for entry in entries) > 256 * 1024 * 1024:
                return False
            names = set()
            for entry in entries:
                name = entry.filename
                if '\x00' in name or name.startswith('/') or '\\' in name:
                    return False
                if any(part == '..' for part in name.split('/')):
                    return False
                if entry.flag_bits & 0x1:
                    return False
                names.add(name)
            return '[Content_Types].xml' in names and required in names
    except (zipfile.BadZipFile, ValueError, OSError, EOFError, NotImplementedError):
        return False


def _valid_content(kind: str, file_name: str, data: bytes) -> bool:
    extension = _extension(file_name)
    if kind == 'skill':
        return extension == '.md' and _valid_text_bytes(data)
    if kind != 'document' or extension is None:
        return False
    if extension in ('.md', '.txt'):
        return _valid_text_bytes(data)
    if extension == '.pdf':
        return _valid_pdf(data)
    if extension in OFFICE_PARTS:
        return _valid_office(extension, data)
    return False


def _atomic_write(path: Path, data: bytes, *, durable: bool = False) -> None:
    """Write next to the target and swap in, so readers never observe a partial file."""
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp: Path | None = None
    try:
        with tempfile.NamedTemporaryFile(dir=path.parent, prefix='.write-', suffix='.tmp',
                                         delete=False) as handle:
            tmp = Path(handle.name)
            handle.write(data)
            handle.flush()
            if durable:
                os.fsync(handle.fileno())
        os.replace(tmp, path)
        tmp = None
    finally:
        if tmp is not None:
            with suppress(OSError):
                tmp.unlink(missing_ok=True)


def _is_link(path: Path) -> bool:
    """True for symlinks and Windows junctions, which must never be followed."""
    try:
        if path.is_symlink():
            return True
        is_junction = getattr(path, 'is_junction', None)
        if is_junction is not None:
            return is_junction()
        # Python 3.11 has no Path.is_junction(); any reparse point is treated as a link safely.
        if os.name != 'nt':
            return False
        try:
            attributes = getattr(path.lstat(), 'st_file_attributes', 0)
        except FileNotFoundError:
            return False
        return bool(attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT)
    except OSError:
        return True


_JUNCTION_TAG = getattr(stat, 'IO_REPARSE_TAG_MOUNT_POINT', None)


def _lstat_is_link(info: os.stat_result) -> bool:
    """Classify an lstat result as a symlink or Windows junction without following it."""
    if stat.S_ISLNK(info.st_mode):
        return True
    return _JUNCTION_TAG is not None and getattr(info, 'st_reparse_tag', 0) == _JUNCTION_TAG


def _resolves_inside(base_real: str, path: Path) -> bool:
    """True when ``path`` (links resolved) is ``base_real`` itself or a path below it."""
    try:
        real = os.path.realpath(path)
    except (OSError, ValueError):
        return False
    base_norm = os.path.normcase(base_real)
    real_norm = os.path.normcase(real)
    if real_norm == base_norm:
        return True
    try:
        return os.path.commonpath((base_norm, real_norm)) == base_norm
    except ValueError:
        return False


def _force_unlink(path: Path) -> None:
    """Remove a file, clearing a Windows read-only attribute before one retry."""
    try:
        os.unlink(path)
        return
    except OSError:
        pass
    with suppress(OSError):
        os.chmod(path, stat.S_IWRITE)
    with suppress(OSError):
        os.unlink(path)


def _force_rmdir(path: Path) -> None:
    try:
        os.rmdir(path)
        return
    except OSError:
        pass
    with suppress(OSError):
        os.chmod(path, stat.S_IWRITE)
    with suppress(OSError):
        os.rmdir(path)


def _remove_entry(path: Path) -> None:
    """Best effort removal that never follows a link out of the storage root."""
    try:
        info = os.lstat(path)
    except OSError:
        return
    if stat.S_ISLNK(info.st_mode) or _is_link(path):
        try:
            os.unlink(path)
        except OSError:
            with suppress(OSError):
                os.rmdir(path)
        return
    if stat.S_ISDIR(info.st_mode):
        try:
            children = list(os.scandir(path))
        except OSError:
            return
        for child in children:
            _remove_entry(Path(child.path))
        _force_rmdir(path)
        return
    _force_unlink(path)


@dataclass
class _UploadTicket:
    upload_id: str
    space: str
    owner: str
    role: str
    token_digest: str
    kind: str
    title: str
    description: str
    file_name: str
    size: int
    sha256: str
    expires_at: float
    created_at: float
    part_count: int = 0
    received: int = 0
    state: str = 'open'
    resource_id: str | None = None


@dataclass
class _Resource:
    id: str
    space: str
    owner: str
    role: str
    kind: str
    title: str
    description: str
    file_name: str
    size: int
    sha256: str
    created_ns: int
    created_at: str


def _resource_meta(resource: _Resource) -> dict:
    return {
        'v': RESOURCE_VERSION,
        'id': resource.id,
        'space': resource.space,
        'owner': resource.owner,
        'role': resource.role,
        'kind': resource.kind,
        'title': resource.title,
        'description': resource.description,
        'fileName': resource.file_name,
        'size': resource.size,
        'sha256': resource.sha256,
        'createdNs': resource.created_ns,
        'createdAt': resource.created_at,
    }


def _resource_from_stored(payload: object, expected_id: str) -> _Resource:
    if not isinstance(payload, dict) or set(payload) != RESOURCE_META_KEYS:
        raise _Invalid()
    if type(payload['v']) is not int or payload['v'] != RESOURCE_VERSION:
        raise _Invalid()
    resource_id = payload['id']
    if (not isinstance(resource_id, str) or resource_id != expected_id
            or not ID_PATTERN.fullmatch(resource_id)):
        raise _Invalid()
    if payload['space'] != LOCAL_SPACE:
        raise _Invalid()
    owner = payload['owner']
    role = payload['role']
    if role != _role_for(owner):
        raise _Invalid()
    kind = payload['kind']
    if kind not in ('document', 'skill'):
        raise _Invalid()
    title = payload['title']
    if not isinstance(title, str) or title != title.strip():
        raise _Invalid()
    if not 1 <= _units(title) <= MAX_TITLE_UNITS:
        raise _Invalid()
    description = payload['description']
    if not isinstance(description, str) or not 0 <= _units(description) <= MAX_DESCRIPTION_UNITS:
        raise _Invalid()
    file_name = payload['fileName']
    if not _valid_file_name(file_name) or not _valid_kind_extension(kind, file_name):
        raise _Invalid()
    size = payload['size']
    if type(size) is not int or not 1 <= size <= MAX_FILE_BYTES:
        raise _Invalid()
    sha256 = payload['sha256']
    if not isinstance(sha256, str) or not HASH_PATTERN.fullmatch(sha256):
        raise _Invalid()
    created_ns = payload['createdNs']
    if type(created_ns) is not int or created_ns <= 0:
        raise _Invalid()
    created_at = payload['createdAt']
    try:
        formatted = _format_time(created_ns)
    except (OverflowError, OSError, ValueError):
        raise _Invalid() from None
    if not isinstance(created_at, str) or created_at != formatted:
        raise _Invalid()
    # Keep one second of headroom so a publish after restart can always sort later.
    if not _can_sort_later(created_ns):
        raise _Invalid() from None
    return _Resource(
        id=resource_id, space=LOCAL_SPACE, owner=owner, role=role, kind=kind,
        title=title, description=description, file_name=file_name, size=size,
        sha256=sha256, created_ns=created_ns, created_at=created_at)


class SharingService:
    """Durable local store for one backend process; resources outlive the process."""

    def __init__(self, root: Path | str):
        self.root = Path(root)
        self.resources_dir = self.root / 'resources'
        self.tmp_dir = self.root / 'tmp'
        self.lock = asyncio.Lock()
        self.uploads: dict[str, _UploadTicket] = {}
        self.resources: dict[str, _Resource] = {}
        self.ready = False
        self._cursor_key = secrets.token_bytes(32)
        self._last_ns = 0

    # -- startup and storage housekeeping -------------------------------------

    def load(self) -> None:
        """Load verified resources and drop uploads left by a previous process."""
        self.resources.clear()
        self.uploads.clear()
        self._last_ns = 0
        self.ready = False
        # A linked root or resources directory could point outside the data root: never follow it.
        if _is_link(self.root) or _is_link(self.resources_dir):
            return
        try:
            self.resources_dir.mkdir(parents=True, exist_ok=True)
            self._clear_temp()
            self._scan_resources()
        except OSError:
            self.resources.clear()
            self._last_ns = 0
            return
        self.ready = True

    def _clear_temp(self) -> None:
        # Upload tickets are bound to a live session, so parts from a previous run can never finish.
        _remove_entry(self.tmp_dir)

    def _scan_resources(self) -> None:
        entries = list(self.resources_dir.iterdir())
        candidates: dict[str, dict[str, Path]] = {}
        unknown: list[Path] = []
        unreadable_stems: set[str] = set()
        for entry in entries:
            stem, dot, extension = entry.name.rpartition('.')
            managed = bool(dot) and extension in ('json', 'bin') and ID_PATTERN.fullmatch(stem)
            try:
                info = os.lstat(entry)
            except OSError as exc:
                # A transient stat failure says nothing about the stored content: keep the
                # entry and skip its resource id instead of discarding healthy files.
                logger.warning('sharing scan skipped %s: stat failed (%s)',
                               entry.name, type(exc).__name__)
                if managed:
                    unreadable_stems.add(stem)
                continue
            if managed and not _lstat_is_link(info) and stat.S_ISREG(info.st_mode):
                candidates.setdefault(stem, {})[extension] = entry
            else:
                unknown.append(entry)
        for stem in unreadable_stems:
            candidates.pop(stem, None)
        for stem, files in candidates.items():
            status, resource = self._load_resource(stem, files.get('json'), files.get('bin'))
            if status is _LoadStatus.UNREADABLE:
                # Keep both files on disk for a later startup; do not register or discard.
                continue
            if status is not _LoadStatus.OK:
                for path in files.values():
                    self._discard(path)
                continue
            self.resources[resource.id] = resource
            self._last_ns = max(self._last_ns, resource.created_ns)
        for path in unknown:
            self._discard(path)

    def _load_resource(self, expected_id: str, meta_path: Path | None,
                       blob_path: Path | None) -> tuple[_LoadStatus, _Resource | None]:
        if meta_path is None or blob_path is None:
            return _LoadStatus.CORRUPT, None
        try:
            if meta_path.stat().st_size > MAX_META_BYTES:
                return _LoadStatus.CORRUPT, None
            raw_meta = meta_path.read_bytes()
        except FileNotFoundError:
            # Vanished after the scan: a race, not proof either file is damaged.
            logger.warning('sharing scan skipped %s: metadata vanished during scan', expected_id)
            return _LoadStatus.UNREADABLE, None
        except (OSError, ValueError, TypeError, OverflowError) as exc:
            logger.warning('sharing scan skipped %s: metadata unreadable (%s)',
                           expected_id, type(exc).__name__)
            return _LoadStatus.UNREADABLE, None
        try:
            resource = _resource_from_stored(_parse_json(raw_meta), expected_id)
        except (_Invalid, ValueError, TypeError, OverflowError):
            return _LoadStatus.CORRUPT, None
        try:
            if blob_path.stat().st_size != resource.size:
                return _LoadStatus.CORRUPT, None
            data = blob_path.read_bytes()
        except FileNotFoundError:
            logger.warning('sharing scan skipped %s: blob vanished during scan', expected_id)
            return _LoadStatus.UNREADABLE, None
        except (OSError, ValueError, TypeError, OverflowError) as exc:
            logger.warning('sharing scan skipped %s: blob unreadable (%s)',
                           expected_id, type(exc).__name__)
            return _LoadStatus.UNREADABLE, None
        if len(data) != resource.size or hashlib.sha256(data).hexdigest() != resource.sha256:
            return _LoadStatus.CORRUPT, None
        return _LoadStatus.OK, resource

    def _discard(self, path: Path) -> None:
        """Best effort removal of a file or directory left in storage."""
        _remove_entry(path)

    def _storage_roots_safe(self) -> bool:
        """Re-check that the storage roots are real directories contained in `root`.

        Only lstat/resolve calls are made so the check stays cheap enough for every request.
        Links are never followed and never cached: once the link is removed the next call
        succeeds again without restarting the service.
        """
        try:
            if _is_link(self.root) or _is_link(self.resources_dir) or _is_link(self.tmp_dir):
                return False
            root_real = os.path.realpath(self.root)
        except (OSError, ValueError):
            return False
        for directory in (self.root, self.resources_dir, self.tmp_dir):
            if not _resolves_inside(root_real, directory):
                return False
        return True

    def _require_roots_safe(self) -> None:
        if not self._storage_roots_safe():
            raise _StorageError()

    def _safe_resource_path(self, name: str) -> Path:
        self._require_roots_safe()
        path = self.resources_dir / name
        if _is_link(path):
            raise _StorageError()
        if not _resolves_inside(os.path.realpath(self.resources_dir), path):
            raise _StorageError()
        return path

    def _safe_upload_dir(self, upload_id: str) -> Path:
        self._require_roots_safe()
        path = self.tmp_dir / upload_id
        if _is_link(path):
            raise _StorageError()
        if not _resolves_inside(os.path.realpath(self.tmp_dir), path):
            raise _StorageError()
        return path

    def _safe_part_path(self, upload_id: str, index: int) -> Path:
        upload_dir = self._safe_upload_dir(upload_id)
        path = upload_dir / f'part-{index}'
        if _is_link(path):
            raise _StorageError()
        if not _resolves_inside(os.path.realpath(upload_dir), path):
            raise _StorageError()
        return path

    # -- pending uploads -------------------------------------------------------

    def _upload_dir(self, upload_id: str) -> Path:
        return self.tmp_dir / upload_id

    def _part_path(self, upload_id: str, index: int) -> Path:
        return self._upload_dir(upload_id) / f'part-{index}'

    def prepare_upload(self, upload_id: str) -> None:
        upload_dir = self._safe_upload_dir(upload_id)
        try:
            upload_dir.mkdir(parents=True, exist_ok=True)
        except OSError:
            raise _StorageError() from None
        if _is_link(upload_dir):
            raise _StorageError()

    def write_part(self, upload_id: str, index: int, data: bytes) -> None:
        path = self._safe_part_path(upload_id, index)
        try:
            _atomic_write(path, data)
        except OSError:
            raise _StorageError() from None

    def read_part(self, upload_id: str, index: int) -> bytes:
        path = self._safe_part_path(upload_id, index)
        try:
            return path.read_bytes()
        except OSError:
            raise _StorageError() from None

    def drop_upload(self, upload_id: str) -> None:
        """Best effort removal of a ticket's temporary directory."""
        try:
            upload_dir = self._safe_upload_dir(upload_id)
        except _StorageError:
            # Linked or escaping storage is never followed or touched; startup cleans leftovers.
            return
        _remove_entry(upload_dir)

    def assemble_parts(self, upload_id: str, ticket: _UploadTicket) -> bytes:
        self._require_roots_safe()
        chunks: list[bytes] = []
        remaining = ticket.size
        for index in range(ticket.part_count):
            expected = min(PART_SIZE, remaining)
            if expected <= 0:
                raise _Invalid()
            chunk = self.read_part(upload_id, index)
            if len(chunk) != expected:
                raise _Invalid()
            chunks.append(chunk)
            remaining -= expected
        if remaining != 0:
            raise _Invalid()
        return b''.join(chunks)

    def fail_upload(self, ticket: _UploadTicket) -> None:
        ticket.state = 'failed'
        ticket.part_count = 0
        ticket.received = 0
        self.drop_upload(ticket.upload_id)

    # -- published resources ---------------------------------------------------

    def publish_resource(self, resource: _Resource, data: bytes) -> None:
        """Write the blob first and the metadata last: the metadata is the commit point."""
        blob = self._safe_resource_path(f'{resource.id}.bin')
        metadata = self._safe_resource_path(f'{resource.id}.json')
        payload = json.dumps(_resource_meta(resource), ensure_ascii=False,
                             separators=(',', ':')).encode('utf-8')
        try:
            _atomic_write(blob, data, durable=True)
        except OSError:
            raise _StorageError() from None
        try:
            _atomic_write(metadata, payload, durable=True)
        except OSError:
            with suppress(OSError):
                blob.unlink(missing_ok=True)
            raise _StorageError() from None

    def read_resource(self, resource: _Resource) -> bytes:
        path = self._safe_resource_path(f'{resource.id}.bin')
        try:
            data = path.read_bytes()
        except FileNotFoundError:
            raise _CorruptResource() from None
        except OSError:
            raise _StorageError() from None
        if len(data) != resource.size or hashlib.sha256(data).hexdigest() != resource.sha256:
            raise _CorruptResource()
        return data

    def unlink_resource(self, resource_id: str) -> None:
        """Remove metadata first: once it is gone the resource is withdrawn even if the blob stays."""
        metadata = self._safe_resource_path(f'{resource_id}.json')
        blob = self._safe_resource_path(f'{resource_id}.bin')
        try:
            metadata.unlink(missing_ok=True)
        except OSError:
            raise _StorageError() from None
        self._discard(blob)

    def forget_resource(self, resource: _Resource) -> None:
        """Best effort self-heal for a resource whose stored bytes failed verification."""
        try:
            metadata = self._safe_resource_path(f'{resource.id}.json')
            blob = self._safe_resource_path(f'{resource.id}.bin')
        except _StorageError:
            # Unsafe or linked storage: leave disk and the in-memory entry untouched.
            return
        self.resources.pop(resource.id, None)
        try:
            metadata.unlink(missing_ok=True)
        except OSError:
            pass
        self._discard(blob)

    # -- tickets, ordering and cursors ----------------------------------------

    def cleanup(self, now: float | None = None) -> None:
        now = time.monotonic() if now is None else now
        if not self._storage_roots_safe():
            # Linked or escaping storage must never be cleaned through; keep tickets for later.
            return
        for upload_id, ticket in list(self.uploads.items()):
            if ticket.expires_at <= now:
                del self.uploads[upload_id]
                self.drop_upload(upload_id)

    async def revoke_session(self, token: bytes) -> None:
        digest = _session_digest(token)
        async with self.lock:
            for upload_id, ticket in list(self.uploads.items()):
                if ticket.token_digest == digest:
                    del self.uploads[upload_id]
                    self.drop_upload(upload_id)

    def next_ns(self) -> int:
        now = time.time_ns()
        if now <= self._last_ns:
            now = self._last_ns + 1
        self._last_ns = now
        return now

    def _b64(self, raw: bytes) -> str:
        return base64.urlsafe_b64encode(raw).rstrip(b'=').decode('ascii')

    def _unb64(self, raw: str) -> bytes:
        if not raw or not re.fullmatch(r'[A-Za-z0-9_-]+', raw):
            raise _Invalid()
        try:
            return base64.urlsafe_b64decode(raw + '=' * (-len(raw) % 4))
        except (ValueError, binascii.Error):
            raise _Invalid() from None

    def make_cursor(self, resource: _Resource, user: str, kind: str | None,
                    query: str, mine: bool) -> str:
        filters = json.dumps([kind, query, mine], ensure_ascii=False,
                             separators=(',', ':')).encode('utf-8')
        payload = {
            'v': 1,
            's': [resource.space, user],
            'f': hashlib.sha256(filters).hexdigest(),
            'k': [resource.created_ns, resource.id],
        }
        raw = json.dumps(payload, ensure_ascii=False, separators=(',', ':')).encode('utf-8')
        signature = hmac.new(self._cursor_key, raw, hashlib.sha256).digest()[:16]
        return self._b64(raw) + '.' + self._b64(signature)

    def read_cursor(self, cursor: str, user: str, kind: str | None,
                    query: str, mine: bool) -> tuple[int, str]:
        if len(cursor) > MAX_CURSOR_LENGTH or '.' not in cursor:
            raise _Invalid()
        encoded, encoded_signature = cursor.split('.', 1)
        raw = self._unb64(encoded)
        signature = self._unb64(encoded_signature)
        expected = hmac.new(self._cursor_key, raw, hashlib.sha256).digest()[:16]
        if not hmac.compare_digest(signature, expected):
            raise _Invalid()
        try:
            payload = json.loads(raw.decode('utf-8'))
        except (UnicodeDecodeError, json.JSONDecodeError):
            raise _Invalid() from None
        if not isinstance(payload, dict) or set(payload) != {'v', 's', 'f', 'k'}:
            raise _Invalid()
        filters = json.dumps([kind, query, mine], ensure_ascii=False,
                             separators=(',', ':')).encode('utf-8')
        if (type(payload['v']) is not int or payload['v'] != 1
                or payload['s'] != [LOCAL_SPACE, user]
                or payload['f'] != hashlib.sha256(filters).hexdigest()):
            raise _Invalid()
        key = payload['k']
        if (not isinstance(key, list) or len(key) != 2
                or type(key[0]) is not int or key[0] < 0
                or not isinstance(key[1], str) or not ID_PATTERN.fullmatch(key[1])):
            raise _Invalid()
        return key[0], key[1]


def _identity(auth, bearer: Callable[[Request], bytes], request: Request) -> tuple[str, str, str]:
    lease = getattr(request.state, 'offline', None)
    username = lease.username if lease else auth.username(bearer(request))
    role = _role_for(username)
    if role is None:
        raise HTTPException(401, MSG_LOGIN)
    return LOCAL_SPACE, username, role


def _view(resource: _Resource, user: str) -> dict:
    return {
        'id': resource.id,
        'kind': resource.kind,
        'title': resource.title,
        'description': resource.description,
        'fileName': resource.file_name,
        'size': resource.size,
        'sha256': resource.sha256,
        'author': resource.owner,
        'role': resource.role,
        'createdAt': resource.created_at,
        'mine': resource.space == LOCAL_SPACE and resource.owner == user,
    }


def add_sharing_routes(api: FastAPI, auth, bearer: Callable[[Request], bytes],
                       service: SharingService, *, relay=None) -> None:
    """Mount the six sharing routes on the local app."""

    def require_storage() -> None:
        if not service.ready:
            raise HTTPException(503, MSG_STORAGE)

    def require_live_storage() -> None:
        # Re-checked inside service.lock so a link swapped in after startup is refused, while
        # service.ready stays untouched: once the link is gone the next request succeeds.
        if not service.ready or not service._storage_roots_safe():
            raise HTTPException(503, MSG_STORAGE)

    @api.get('/sharing/v1/resources')
    async def list_resources(request: Request):
        space, user, _role = _identity(auth, bearer, request)
        remote = relay is not None and not getattr(request.state, 'offline', None)
        if not remote:
            require_storage()
        query = request.query_params.get('q', '')
        try:
            if _units(query) > MAX_QUERY_UNITS:
                raise _Invalid()
        except _Invalid:
            raise HTTPException(422, MSG_INVALID) from None
        raw_kind = request.query_params.get('kind')
        if raw_kind:
            if raw_kind not in ('document', 'skill'):
                raise HTTPException(422, MSG_INVALID)
            kind: str | None = raw_kind
        else:
            kind = None
        raw_mine = request.query_params.get('mine', 'false')
        if raw_mine not in ('true', 'false'):
            raise HTTPException(422, MSG_INVALID)
        mine = raw_mine == 'true' or getattr(request.state, 'offline', None) is not None
        raw_limit = request.query_params.get('limit', '20')
        if not re.fullmatch(r'[0-9]{1,3}', raw_limit):
            raise HTTPException(422, MSG_INVALID)
        limit = int(raw_limit)
        if not 1 <= limit <= MAX_LIST_LIMIT:
            raise HTTPException(422, MSG_INVALID)
        if remote:
            params = {'q': query, 'mine': raw_mine, 'limit': str(limit)}
            if kind:
                params['kind'] = kind
            cursor = request.query_params.get('cursor', '')
            if len(cursor) > MAX_CURSOR_LENGTH:
                raise HTTPException(422, MSG_INVALID)
            if cursor:
                params['cursor'] = cursor
            return await relay(request, 'resources', params=params)

        async with service.lock:
            require_live_storage()
            service.cleanup()
            after: tuple[int, str] | None = None
            cursor = request.query_params.get('cursor', '')
            if cursor:
                try:
                    after = service.read_cursor(cursor, user, kind, query, mine)
                except _Invalid:
                    raise HTTPException(422, MSG_INVALID) from None
            needle = query.casefold()
            matches = [
                item for item in service.resources.values()
                if item.space == space
                and (kind is None or item.kind == kind)
                and (not mine or item.owner == user)
                and (not needle or needle in item.title.casefold()
                     or needle in item.description.casefold()
                     or needle in item.owner.casefold())
            ]
            matches.sort(key=lambda item: (item.created_ns, item.id), reverse=True)
            if after is not None:
                matches = [item for item in matches if (item.created_ns, item.id) < after]

            if not matches:
                body = json.dumps({'items': [], 'nextCursor': None},
                                  ensure_ascii=False, separators=(',', ':')).encode('utf-8')
                return Response(content=body, media_type='application/json')

            count = min(limit, len(matches))
            while True:
                page = matches[:count]
                more = len(matches) > count
                next_cursor = (service.make_cursor(page[-1], user, kind, query, mine)
                               if more else None)
                body = json.dumps(
                    {'items': [_view(item, user) for item in page], 'nextCursor': next_cursor},
                    ensure_ascii=False, separators=(',', ':')).encode('utf-8')
                if len(body) <= MAX_RESPONSE_BYTES or count <= 1:
                    break
                count -= 1
            return Response(content=body, media_type='application/json')

    @api.post('/sharing/v1/uploads', status_code=201)
    async def create_upload(request: Request):
        space, user, role = _identity(auth, bearer, request)
        if relay is None:
            require_storage()
        media_type = request.headers.get('content-type', '').split(';', 1)[0].strip().lower()
        if media_type != 'application/json':
            raise HTTPException(422, MSG_INVALID)
        raw = await request.body()
        if len(raw) > MAX_JSON_BYTES:
            raise HTTPException(413, MSG_TOO_LARGE)
        try:
            meta = _validate_metadata(_parse_json(raw))
        except _Invalid:
            raise HTTPException(422, MSG_INVALID) from None
        if relay is not None:
            return await relay(request, 'uploads', data=json.dumps(meta).encode(), media='application/json')
        token_digest = _session_digest(bearer(request))
        async with service.lock:
            require_live_storage()
            service.cleanup()
            pending = [ticket for ticket in service.uploads.values()
                       if ticket.state == 'open' and ticket.space == space and ticket.owner == user]
            if (len(pending) >= MAX_PENDING_UPLOADS
                    or sum(ticket.size for ticket in pending) + meta['size'] > MAX_PENDING_BYTES):
                raise HTTPException(429, MSG_RATE)
            upload_id = 'up_' + secrets.token_hex(12)
            try:
                service.prepare_upload(upload_id)
            except _StorageError:
                raise HTTPException(503, MSG_STORAGE) from None
            service.uploads[upload_id] = _UploadTicket(
                upload_id=upload_id, space=space, owner=user, role=role,
                token_digest=token_digest, kind=meta['kind'], title=meta['title'],
                description=meta['description'], file_name=meta['fileName'],
                size=meta['size'], sha256=meta['sha256'],
                expires_at=time.monotonic() + TICKET_TTL, created_at=time.monotonic())
        return JSONResponse({'uploadId': upload_id}, status_code=201)

    @api.post('/sharing/v1/uploads/{upload_id}/parts/{index}')
    async def upload_part(request: Request, upload_id: str, index: str):
        space, user, _role = _identity(auth, bearer, request)
        if relay is None:
            require_storage()
        if not ID_PATTERN.fullmatch(upload_id):
            raise HTTPException(404, MSG_NOT_FOUND)
        if not re.fullmatch(r'(0|[1-9][0-9]{0,5})', index):
            raise HTTPException(422, MSG_INVALID)
        part_index = int(index)
        media_type = request.headers.get('content-type', '').split(';', 1)[0].strip().lower()
        if media_type != 'application/octet-stream':
            raise HTTPException(422, MSG_INVALID)
        raw = await request.body()
        if len(raw) > PART_SIZE:
            raise HTTPException(413, MSG_TOO_LARGE)
        if relay is not None:
            return await relay(request, f'uploads/{upload_id}/parts/{index}', upload_id=upload_id,
                               data=raw, media='application/octet-stream')
        token_digest = _session_digest(bearer(request))
        async with service.lock:
            require_live_storage()
            service.cleanup()
            ticket = service.uploads.get(upload_id)
            if (ticket is None or ticket.space != space or ticket.owner != user
                    or not hmac.compare_digest(ticket.token_digest, token_digest)):
                raise HTTPException(404, MSG_NOT_FOUND)
            if ticket.state != 'open':
                raise HTTPException(409, MSG_CONFLICT)
            if part_index < ticket.part_count:
                try:
                    existing = service.read_part(upload_id, part_index)
                except _StorageError:
                    raise HTTPException(503, MSG_STORAGE) from None
                if existing == raw:
                    return Response(status_code=204)
                raise HTTPException(409, MSG_CONFLICT)
            if part_index > ticket.part_count:
                raise HTTPException(409, MSG_CONFLICT)
            remaining = ticket.size - ticket.received
            if remaining <= 0:
                raise HTTPException(409, MSG_CONFLICT)
            if len(raw) != min(PART_SIZE, remaining):
                raise HTTPException(422, MSG_INVALID)
            try:
                service.write_part(upload_id, part_index, raw)
            except _StorageError:
                raise HTTPException(503, MSG_STORAGE) from None
            ticket.part_count += 1
            ticket.received += len(raw)
        return Response(status_code=204)

    @api.post('/sharing/v1/uploads/{upload_id}/complete')
    async def complete_upload(request: Request, upload_id: str):
        space, user, _role = _identity(auth, bearer, request)
        if relay is None:
            require_storage()
        if not ID_PATTERN.fullmatch(upload_id):
            raise HTTPException(404, MSG_NOT_FOUND)
        if len(await request.body()) != 0:
            raise HTTPException(422, MSG_INVALID)
        if relay is not None:
            return await relay(request, f'uploads/{upload_id}/complete', upload_id=upload_id)
        token_digest = _session_digest(bearer(request))
        async with service.lock:
            require_live_storage()
            service.cleanup()
            ticket = service.uploads.get(upload_id)
            if (ticket is None or ticket.space != space or ticket.owner != user
                    or not hmac.compare_digest(ticket.token_digest, token_digest)):
                raise HTTPException(404, MSG_NOT_FOUND)
            if ticket.state == 'completed':
                return Response(status_code=204)
            if ticket.state != 'open':
                raise HTTPException(409, MSG_CONFLICT)
            if ticket.received != ticket.size:
                raise HTTPException(409, MSG_UPLOAD_INCOMPLETE)
            try:
                data = service.assemble_parts(upload_id, ticket)
            except _StorageError:
                raise HTTPException(503, MSG_STORAGE) from None
            except _Invalid:
                service.fail_upload(ticket)
                raise HTTPException(409, MSG_UPLOAD_INCOMPLETE) from None
            if len(data) != ticket.size:
                service.fail_upload(ticket)
                raise HTTPException(422, MSG_INVALID)
            actual = hashlib.sha256(data).hexdigest()
            if not hmac.compare_digest(actual, ticket.sha256):
                service.fail_upload(ticket)
                raise HTTPException(422, MSG_HASH)
            if not _valid_content(ticket.kind, ticket.file_name, data):
                service.fail_upload(ticket)
                raise HTTPException(422, MSG_INVALID)
            resource_id = 'res_' + secrets.token_hex(12)
            created_ns = service.next_ns()
            try:
                created_at = _format_time(created_ns)
                if not _can_sort_later(created_ns):
                    raise _StorageError()
                resource = _Resource(
                    id=resource_id, space=ticket.space, owner=ticket.owner, role=ticket.role,
                    kind=ticket.kind, title=ticket.title, description=ticket.description,
                    file_name=ticket.file_name, size=ticket.size, sha256=ticket.sha256,
                    created_ns=created_ns, created_at=created_at)
                service.publish_resource(resource, data)
            except (_StorageError, OverflowError, OSError, ValueError):
                raise HTTPException(503, MSG_STORAGE) from None
            service.resources[resource_id] = resource
            ticket.state = 'completed'
            ticket.resource_id = resource_id
            service.drop_upload(upload_id)
        return Response(status_code=204)

    @api.get('/sharing/v1/resources/{resource_id}/content')
    async def download_resource(request: Request, resource_id: str):
        space, user, _role = _identity(auth, bearer, request)
        remote = relay is not None and not getattr(request.state, 'offline', None)
        if not remote:
            require_storage()
        if not ID_PATTERN.fullmatch(resource_id):
            raise HTTPException(404, MSG_NOT_FOUND)
        if remote:
            return await relay(request, f'resources/{resource_id}/content')
        async with service.lock:
            require_live_storage()
            resource = service.resources.get(resource_id)
            if (resource is None or resource.space != space or
                    (getattr(request.state, 'offline', None) and resource.owner != user)):
                raise HTTPException(404, MSG_NOT_FOUND)
            try:
                data = service.read_resource(resource)
            except _CorruptResource:
                service.forget_resource(resource)
                raise HTTPException(503, MSG_STORAGE) from None
            except _StorageError:
                raise HTTPException(503, MSG_STORAGE) from None
        return Response(content=data, media_type='application/octet-stream',
                        headers={'Content-Length': str(len(data))})

    @api.delete('/sharing/v1/resources/{resource_id}')
    async def withdraw_resource(request: Request, resource_id: str):
        space, user, _role = _identity(auth, bearer, request)
        if relay is None:
            require_storage()
        if not ID_PATTERN.fullmatch(resource_id):
            raise HTTPException(404, MSG_NOT_FOUND)
        if relay is not None:
            return await relay(request, f'resources/{resource_id}')
        async with service.lock:
            require_live_storage()
            resource = service.resources.get(resource_id)
            if resource is None or resource.space != space:
                raise HTTPException(404, MSG_NOT_FOUND)
            if resource.owner != user:
                raise HTTPException(403, MSG_FORBIDDEN)
            try:
                service.unlink_resource(resource_id)
            except _StorageError:
                raise HTTPException(503, MSG_STORAGE) from None
            del service.resources[resource_id]
            for upload_id, ticket in list(service.uploads.items()):
                if ticket.resource_id == resource_id:
                    del service.uploads[upload_id]
                    service.drop_upload(upload_id)
        return Response(status_code=204)
