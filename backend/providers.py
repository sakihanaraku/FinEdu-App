"""Provider profiles: where a model request goes and which request shape it uses.

DeepSeek keeps its documented extras (`thinking`, `reasoning_effort`, `stream_options`
and the Files API).  A custom provider is an OpenAI-compatible service: `/models` for
discovery and `/chat/completions` for generation, with the input modalities of every
enabled model declared by the user instead of read from provider metadata.

Only fixed, user-safe messages may cross the API boundary.
"""
import json
import re
from dataclasses import dataclass, field
from urllib.parse import urlsplit

DEEPSEEK = 'deepseek'
CUSTOM = 'custom'
PROVIDERS = (DEEPSEEK, CUSTOM)
DEEPSEEK_BASE_URL = 'https://api.deepseek.com'

MAX_BASE_URL = 256
MAX_DISPLAY_NAME = 40
MAX_CUSTOM_KEY = 512
MAX_CONFIG_BYTES = 8192
MAX_MODELS = 200
MAX_MODEL_NAME = 128
INPUT_MODALITIES = ('text', 'image', 'file')
OUTPUT_MODALITIES = ('text',)

MODEL_ID_RE = re.compile(r'[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}')
PATH_RE = re.compile(r'(?:/[A-Za-z0-9._~%-]+)*')
LOOPBACK_HOSTS = {'localhost', '127.0.0.1', '::1'}

BASE_URL_MESSAGE = '接口地址不正确：请填写以 http:// 或 https:// 开头的服务地址，非本机地址必须使用 https。'
NAME_MESSAGE = '显示名称不正确：需为 1–40 个可打印字符。'
CUSTOM_KEY_MESSAGE = '密钥格式不正确，请检查后重试。'
MODELS_MESSAGE = '请至少启用一个模型，且每个模型都需要支持文本输入。'
CONFIG_MESSAGE = '自定义提供商配置无法读取，请重新配置。'


class ProviderError(ValueError):
    """Invalid provider configuration; the message is safe to show to the user."""


@dataclass(frozen=True)
class Provider:
    """One usable credential together with the endpoint it must be used with."""

    kind: str
    key: bytes = field(repr=False)
    base_url: str = DEEPSEEK_BASE_URL

    @property
    def custom(self) -> bool:
        return self.kind == CUSTOM

    def url(self, path: str) -> str:
        return self.base_url + path

    def secret(self) -> str:
        return self.key.decode('ascii', 'ignore')

    def headers(self, extra: dict | None = None) -> dict:
        headers = {b'Authorization': b'Bearer ' + self.key}
        if extra:
            headers.update(extra)
        return headers


def deepseek(key) -> Provider:
    if not isinstance(key, (bytes, bytearray)) or not key:
        raise ProviderError('请先配置 DeepSeek 密钥。')
    return Provider(DEEPSEEK, bytes(key))


def custom(config: dict) -> Provider:
    return Provider(CUSTOM, config['key'], config['baseUrl'])


def as_provider(value) -> Provider:
    """Accept a raw key (the historical DeepSeek contract) or a ready provider."""
    if isinstance(value, Provider):
        return value
    return deepseek(value)


def normalize_base_url(text) -> str:
    """Return the service root that `/models` and `/chat/completions` are appended to."""
    if not isinstance(text, str):
        raise ProviderError(BASE_URL_MESSAGE)
    value = text.strip()
    if not value or len(value) > MAX_BASE_URL or not value.isascii() or not value.isprintable():
        raise ProviderError(BASE_URL_MESSAGE)
    parts = urlsplit(value)
    scheme = parts.scheme.lower()
    if scheme not in ('http', 'https') or not parts.hostname:
        raise ProviderError(BASE_URL_MESSAGE)
    if parts.username or parts.password or parts.query or parts.fragment or '@' in parts.netloc:
        raise ProviderError(BASE_URL_MESSAGE)
    host = parts.hostname.lower()
    if scheme == 'http' and host not in LOOPBACK_HOSTS:
        raise ProviderError(BASE_URL_MESSAGE)
    try:
        port = parts.port
    except ValueError:
        raise ProviderError(BASE_URL_MESSAGE) from None
    path = parts.path.rstrip('/')
    for suffix in ('/chat/completions', '/models'):
        if path.endswith(suffix):
            path = path[:-len(suffix)].rstrip('/')
    if path and not PATH_RE.fullmatch(path):
        raise ProviderError(BASE_URL_MESSAGE)
    netloc = f'[{host}]' if ':' in host else host
    if port is not None:
        netloc = f'{netloc}:{port}'
    return f'{scheme}://{netloc}{path}'


def valid_model_id(value) -> bool:
    return isinstance(value, str) and bool(MODEL_ID_RE.fullmatch(value))


def valid_display_name(value) -> bool:
    return (isinstance(value, str) and 1 <= len(value.strip()) <= MAX_DISPLAY_NAME
            and value.isprintable() and not any(ord(ch) < 32 or ord(ch) == 127 for ch in value))


def valid_custom_key(value) -> bool:
    """Custom keys may be shorter than a DeepSeek key, but stay printable ASCII."""
    return (isinstance(value, (bytes, bytearray)) and 1 <= len(value) <= MAX_CUSTOM_KEY
            and all(33 <= ch <= 126 for ch in value))


def _model_entry(item) -> dict:
    """One enabled model: its id, a display name and the input modalities the user declared."""
    if not isinstance(item, dict) or set(item) - {'id', 'name', 'input'}:
        raise ProviderError(MODELS_MESSAGE)
    model_id = item.get('id')
    if not valid_model_id(model_id):
        raise ProviderError(MODELS_MESSAGE)
    name = item.get('name', model_id)
    if (not isinstance(name, str) or not name.strip() or not name.isprintable()
            or len(name) > MAX_MODEL_NAME or any(ord(ch) < 32 or ord(ch) == 127 for ch in name)):
        name = model_id
    raw = item.get('input', ['text'])
    if not isinstance(raw, list) or not all(isinstance(x, str) for x in raw):
        raise ProviderError(MODELS_MESSAGE)
    modalities = [x for x in INPUT_MODALITIES if x in raw]
    if 'text' not in modalities:
        # The application can only read and write text, so text input is never optional.
        raise ProviderError(MODELS_MESSAGE)
    return {'id': model_id, 'name': name.strip(), 'input': modalities}


def build_config(name, base_url, key, models) -> dict:
    if not valid_display_name(name):
        raise ProviderError(NAME_MESSAGE)
    url = normalize_base_url(base_url)
    if not valid_custom_key(key):
        raise ProviderError(CUSTOM_KEY_MESSAGE)
    if not isinstance(models, (list, tuple)) or not models or len(models) > MAX_MODELS:
        raise ProviderError(MODELS_MESSAGE)
    entries: list[dict] = []
    for item in models:
        entry = _model_entry(item)
        if all(entry['id'] != seen['id'] for seen in entries):
            entries.append(entry)
    return {'name': name.strip(), 'baseUrl': url, 'key': bytes(key), 'models': entries}


def encode_config(config: dict) -> bytes:
    payload = {'v': 2, 'name': config['name'], 'baseUrl': config['baseUrl'],
               'key': config['key'].decode('ascii'), 'models': config['models']}
    blob = json.dumps(payload, ensure_ascii=False, separators=(',', ':')).encode('utf-8')
    if len(blob) > MAX_CONFIG_BYTES:
        raise ProviderError(CONFIG_MESSAGE)
    return blob


def decode_config(blob) -> dict:
    """Read a stored configuration; anything unexpected is a load error, never a crash."""
    if not isinstance(blob, (bytes, bytearray)) or not blob or len(blob) > MAX_CONFIG_BYTES:
        raise ProviderError(CONFIG_MESSAGE)
    try:
        payload = json.loads(bytes(blob).decode('utf-8'))
    except (ValueError, RecursionError):
        raise ProviderError(CONFIG_MESSAGE) from None
    if (not isinstance(payload, dict) or payload.get('v') != 2
            or set(payload) != {'v', 'name', 'baseUrl', 'key', 'models'}
            or not isinstance(payload['key'], str)):
        raise ProviderError(CONFIG_MESSAGE)
    return build_config(payload['name'], payload['baseUrl'], payload['key'].encode('utf-8'),
                        payload['models'])


def mask_custom_key(key) -> str | None:
    """A short key must never be revealed by its own mask: at most half of it is shown."""
    if not key:
        return None
    return key[:min(6, len(key) // 2)].decode('ascii', 'replace') + '•' * 8
