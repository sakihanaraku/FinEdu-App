"""Online multimodal attachments gated by API-reported model capabilities.

The online authority for multimodal support is the provider's own model metadata:
a model accepts images only when the API reports the ``image`` input modality, and
accepts uploaded files only when the API reports a file/document capability. The UI
must never assume a model supports either kind.

Attachments live in memory for the current login only, are consumed when a job is
accepted, and are cleared on logout/revocation. Offline mode uses ``OfflineMultimodal``
which reports itself unavailable and rejects uploads; a future local-model adapter can
implement the same ``MultimodalProvider`` interface without changing callers.
"""
import base64
import binascii
import io
import re
import secrets
import threading
import time
import zipfile
from dataclasses import dataclass
from typing import Mapping, Protocol, Sequence

OFFLINE_MULTIMODAL = '离线状态下不可用多模态。'
MAX_IMAGE_BYTES = 8 * 1024 * 1024
MAX_FILE_BYTES = 8 * 1024 * 1024
MAX_ATTACHMENTS_PER_MESSAGE = 4
MAX_PENDING_PER_USER = 12
MAX_PENDING_BYTES_PER_USER = 32 * 1024 * 1024
ATTACHMENT_TTL_SECONDS = 30 * 60
# Base64 inflates an 8 MiB file to ~10.7 MiB; leave room for the JSON envelope and name.
ATTACHMENT_BODY_LIMIT = 12 * 1024 * 1024
ATTACHMENT_NAME_CHARS = 120
ATTACHMENT_ID_RE = re.compile(r'^[A-Za-z0-9_-]{16,64}$')
FILE_ID_RE = re.compile(r'^file-api-[A-Za-z0-9_-]{1,128}$')

INPUT_MODALITIES = ('text', 'image', 'file', 'document')
FILE_TOKENS = {'file', 'files', 'document', 'documents', 'upload', 'uploads', 'attachment', 'attachments'}

_TEXT_EXTENSIONS = {
    '.txt', '.md', '.markdown', '.csv', '.tsv', '.json', '.jsonl', '.yaml', '.yml', '.xml', '.html',
    '.htm', '.css', '.js', '.ts', '.jsx', '.tsx', '.py', '.java', '.c', '.h', '.cpp', '.hpp', '.cs',
    '.go', '.rs', '.rb', '.php', '.sh', '.sql', '.tex', '.log', '.ini', '.toml', '.cfg', '.conf',
}
_OLE_MAGIC = b'\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1'
_ZIP_MAGIC = b'PK\x03\x04'


class AttachmentError(Exception):
    """Only fixed, user-safe messages may cross the API boundary."""

    def __init__(self, message: str, status: int = 400):
        super().__init__(message)
        self.status = status


@dataclass(frozen=True)
class AttachmentDraft:
    id: str
    owner: str
    name: str
    kind: str  # 'image' | 'file'
    media_type: str
    purpose: str  # Files API purpose for kind == 'file'
    data: bytes
    size: int
    created: float


def model_capabilities(item: Mapping) -> dict:
    """Read the provider-declared input capabilities for one /models entry.

    ``input_modalities`` is the documented field (``text``, ``image``). File support is
    recognized from a ``file``/``document`` modality or an explicit file declaration in
    ``api_capabilities``/``capabilities``. Unknown/missing fields mean unsupported.
    """
    raw = item.get('input_modalities')
    modalities = [x.strip().lower() for x in raw if isinstance(x, str)] if isinstance(raw, list) else []
    images = 'image' in modalities
    files = bool(set(modalities) & {'file', 'files', 'document', 'documents'})
    if not files:
        files = _declares_files(item.get('api_capabilities')) or _declares_files(item.get('capabilities'))
    return {'images': images, 'files': files}


def _declares_files(node, depth: int = 0) -> bool:
    if depth > 4 or node is None:
        return False
    if isinstance(node, str):
        tokens = {token for token in re.split(r'[^a-z0-9]+', node.lower()) if token}
        return bool(tokens & FILE_TOKENS)
    if isinstance(node, Mapping):
        for key, value in list(node.items())[:64]:
            if not isinstance(key, str):
                continue
            tokens = {token for token in re.split(r'[^a-z0-9]+', key.lower()) if token}
            if tokens & FILE_TOKENS:
                if value is True:
                    return True
                if isinstance(value, str) and value.strip().lower() in (
                        'true', 'yes', 'enabled', 'supported', 'available', 'on', 'file', 'files',
                        'document', 'documents'):
                    return True
                if isinstance(value, (list, tuple)):
                    for entry in value[:32]:
                        if isinstance(entry, str) and {
                                token for token in re.split(r'[^a-z0-9]+', entry.lower()) if token
                        } & FILE_TOKENS:
                            return True
            if _declares_files(value, depth + 1):
                return True
        return False
    if isinstance(node, (list, tuple)):
        for entry in node[:64]:
            if _declares_files(entry, depth + 1):
                return True
    return False


def _clean_name(name: str) -> str:
    if not isinstance(name, str):
        raise AttachmentError('请检查附件名称和内容。')
    name = name.replace('\\', '/').rsplit('/', 1)[-1]
    name = ''.join(ch for ch in name if ch.isprintable() and ch not in '\x00\r\n\t')
    name = name.strip()
    while name.startswith('.'):
        name = name[1:]
    if not name or len(name) > ATTACHMENT_NAME_CHARS or '/' in name:
        raise AttachmentError('附件名称无效。')
    return name


def _image_mime(data: bytes) -> str | None:
    if data.startswith(b'\xff\xd8\xff'):
        return 'image/jpeg'
    if data.startswith(b'\x89PNG\r\n\x1a\n'):
        return 'image/png'
    if data.startswith((b'GIF87a', b'GIF89a')):
        return 'image/gif'
    if len(data) >= 12 and data[:4] == b'RIFF' and data[8:12] == b'WEBP':
        return 'image/webp'
    return None


def _office_kind(name: str, data: bytes) -> tuple[str, str, str] | None:
    ext = name.rsplit('.', 1)[-1].lower() if '.' in name else ''
    if data.startswith(b'%PDF-'):
        return 'file', 'application/pdf', 'text_recognition'
    if data.startswith(_OLE_MAGIC):
        if ext in ('doc', 'ppt'):
            return ('file', 'application/msword' if ext == 'doc' else 'application/vnd.ms-powerpoint',
                    'text_recognition')
        if ext == 'xls':
            return 'file', 'application/vnd.ms-excel', 'user_data'
        raise AttachmentError('不支持该文件类型。')
    if data.startswith(_ZIP_MAGIC):
        try:
            with zipfile.ZipFile(io.BytesIO(data)) as archive:
                names = set(archive.namelist())
        except (zipfile.BadZipFile, OSError, ValueError, EOFError):
            raise AttachmentError('不支持该文件类型。') from None
        if 'word/document.xml' in names:
            return 'file', 'application/vnd.openxmlformats-officedocument.wordprocessingml.document', 'text_recognition'
        if 'ppt/presentation.xml' in names:
            return 'file', 'application/vnd.openxmlformats-officedocument.presentationml.presentation', 'text_recognition'
        if 'xl/workbook.xml' in names:
            return 'file', 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet', 'user_data'
        if 'META-INF/container.xml' in names and ext == 'epub':
            return 'file', 'application/epub+zip', 'user_data'
        raise AttachmentError('不支持该文件类型。')
    return None


def classify_attachment(name: str, data: bytes) -> tuple[str, str, str]:
    """Return (kind, media_type, purpose) using content first, never the declared MIME."""
    if not data:
        raise AttachmentError('附件内容为空。')
    if len(data) > MAX_FILE_BYTES:
        raise AttachmentError('附件过大，单个附件不能超过 8 MB。', 413)
    mime = _image_mime(data)
    if mime is not None:
        if len(data) > MAX_IMAGE_BYTES:
            raise AttachmentError('附件过大，单个附件不能超过 8 MB。', 413)
        return 'image', mime, ''
    office = _office_kind(name, data)
    if office is not None:
        return office
    ext = ('.' + name.rsplit('.', 1)[-1].lower()) if '.' in name else ''
    if ext in _TEXT_EXTENSIONS:
        if b'\x00' in data:
            raise AttachmentError('不支持该文件类型。')
        try:
            data.decode('utf-8-sig')
        except UnicodeDecodeError:
            raise AttachmentError('仅支持 UTF-8 编码的文本文件。') from None
        return 'file', 'text/plain', 'user_data'
    raise AttachmentError('不支持该文件类型。')


class AttachmentStore:
    """In-memory, per-account pending attachments (never written to disk)."""

    def __init__(self, *, clock=time.monotonic, ttl: float = ATTACHMENT_TTL_SECONDS,
                 max_pending: int = MAX_PENDING_PER_USER,
                 max_bytes: int = MAX_PENDING_BYTES_PER_USER):
        self.clock = clock
        self.ttl = ttl
        self.max_pending = max_pending
        self.max_bytes = max_bytes
        self._lock = threading.Lock()
        self._items: dict[str, dict[str, AttachmentDraft]] = {}

    def _prune_locked(self, owner: str, now: float):
        bucket = self._items.get(owner)
        if not bucket:
            return {}
        for attachment_id, draft in list(bucket.items()):
            if now - draft.created >= self.ttl:
                bucket.pop(attachment_id, None)
        if not bucket:
            self._items.pop(owner, None)
        return bucket

    def add(self, owner: str, name: str, data: bytes) -> AttachmentDraft:
        name = _clean_name(name)
        if not isinstance(data, (bytes, bytearray)):
            raise AttachmentError('附件内容无效。')
        data = bytes(data)
        kind, media_type, purpose = classify_attachment(name, data)
        with self._lock:
            now = self.clock()
            bucket = self._prune_locked(owner, now)
            if len(bucket) >= self.max_pending:
                raise AttachmentError('待发送附件过多，请先发送或移除部分附件。', 409)
            if sum(item.size for item in bucket.values()) + len(data) > self.max_bytes:
                raise AttachmentError('待发送附件总大小过大，请减少附件。', 409)
            draft = AttachmentDraft(secrets.token_urlsafe(18), owner, name, kind, media_type, purpose,
                                    data, len(data), now)
            bucket[draft.id] = draft
            self._items.setdefault(owner, bucket)
            return draft

    def select(self, owner: str, ids: Sequence[str]) -> list[AttachmentDraft]:
        with self._lock:
            now = self.clock()
            bucket = self._prune_locked(owner, now)
            selected = []
            for attachment_id in ids:
                if (not isinstance(attachment_id, str) or not ATTACHMENT_ID_RE.fullmatch(attachment_id)
                        or attachment_id not in bucket):
                    raise AttachmentError('附件已失效，请重新上传。', 409)
                selected.append(bucket[attachment_id])
            return selected

    def remove(self, owner: str, ids: Sequence[str]):
        with self._lock:
            bucket = self._items.get(owner)
            if not bucket:
                return
            for attachment_id in ids:
                bucket.pop(attachment_id, None)
            if not bucket:
                self._items.pop(owner, None)

    def discard(self, owner: str, attachment_id: str) -> bool:
        with self._lock:
            bucket = self._items.get(owner)
            if not bucket or attachment_id not in bucket:
                return False
            bucket.pop(attachment_id, None)
            if not bucket:
                self._items.pop(owner, None)
            return True

    def clear(self, owner: str):
        with self._lock:
            self._items.pop(owner, None)

    def count(self, owner: str) -> int:
        with self._lock:
            return len(self._prune_locked(owner, self.clock()))

    @staticmethod
    def public(draft: AttachmentDraft) -> dict:
        return {'id': draft.id, 'name': draft.name, 'kind': draft.kind,
                'size': draft.size, 'mediaType': draft.media_type}


@dataclass(frozen=True)
class ProviderState:
    provider: str
    online: bool
    available: bool
    kinds: tuple[str, ...]
    reason: str

    def view(self) -> dict:
        return {'provider': self.provider, 'online': self.online, 'available': self.available,
                'kinds': list(self.kinds), 'reason': self.reason}


class MultimodalProvider(Protocol):
    """Extension point: an offline local-model adapter can implement this protocol later."""

    def state(self) -> ProviderState: ...

    def require_upload(self) -> None: ...


class ApiMultimodal:
    """Online DeepSeek API provider. Per-model kinds are reported by GET /models capabilities."""

    def state(self) -> ProviderState:
        return ProviderState('deepseek-api', True, True, ('image', 'file'), '')

    def require_upload(self) -> None:
        return None


class OfflineMultimodal:
    """Offline stub: multimodal is unavailable and no upload/model call is attempted.

    A future offline local-model adapter implements MultimodalProvider with the same
    state/require_upload contract (and its own transfer method) instead of this stub.
    """

    def state(self) -> ProviderState:
        return ProviderState('offline', False, False, (), OFFLINE_MULTIMODAL)

    def require_upload(self) -> None:
        raise AttachmentError(OFFLINE_MULTIMODAL, 403)


def decode_attachment_payload(payload) -> tuple[str, bytes]:
    if (not isinstance(payload, dict) or set(payload) != {'name', 'data'}
            or not all(isinstance(value, str) for value in payload.values())):
        raise AttachmentError('请检查附件名称和内容。')
    try:
        data = base64.b64decode(payload['data'], validate=True)
    except (ValueError, binascii.Error, RecursionError):
        raise AttachmentError('附件内容无效。') from None
    return payload['name'], data
