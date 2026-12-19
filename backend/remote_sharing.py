"""Per-login bridge to the signed policy's unified server. No local credentials on the wire."""
import asyncio
import json
import time

import httpx
from fastapi import HTTPException
from fastapi.responses import Response

from .offline import AuthorityUnavailable
from .remote_authority import Access, RemoteAuthority
from .sharing import (ID_PATTERN, MAX_FILE_BYTES, MAX_RESPONSE_BYTES, MSG_CONFLICT, MSG_FORBIDDEN,
                      MSG_INVALID, MSG_NOT_FOUND, MSG_RATE, MSG_STORAGE, MSG_TOO_LARGE, TICKET_TTL)

ERRORS = {400: MSG_INVALID, 403: MSG_FORBIDDEN, 404: MSG_NOT_FOUND, 409: MSG_CONFLICT,
          413: MSG_TOO_LARGE, 422: MSG_INVALID, 429: MSG_RATE, 503: MSG_STORAGE}


class SharingSession:
    """One instance per online desktop session, including concurrent logins of the same user."""

    def __init__(self, authority: RemoteAuthority):
        self.authority = authority
        self.subject = ''
        self.access: Access | None = None
        self.refresh_lock = asyncio.Lock()
        self.uploads: dict[str, tuple[Access, float]] = {}

    def confirm(self, subject: str) -> int:
        cap, self.access = self.authority.authorize(subject)
        self.subject = subject
        return cap

    def close(self):
        self.subject = ''
        self.access = None
        self.uploads.clear()

    def _live(self):
        if not self.subject:
            raise HTTPException(401, '请先登录。')

    async def _current(self, rejected: Access | None = None) -> Access:
        async with self.refresh_lock:
            self._live()
            current = self.access
            if current and current is not rejected and current.expires > self.authority.clock() + 30:
                return current
            # Refresh the online capability only. Never renew an offline grant here.
            _, fresh = await asyncio.to_thread(self.authority.authorize, self.subject)
            self._live()
            if not fresh:
                raise AuthorityUnavailable()
            self.access = fresh
            return fresh

    async def send(self, client: httpx.AsyncClient, method: str, route: str, *, params=None,
                   data: bytes = b'', media: str = '', upload_id: str = '') -> Response:
        self._live()
        creating = route == 'uploads'
        download = route.endswith('/content')
        expected = 201 if creating else 200 if method == 'GET' else 204
        limit = MAX_FILE_BYTES if download else MAX_RESPONSE_BYTES
        # The C server pins a ticket to the exact access token. A concurrent list
        # refresh must not silently switch credentials under an ongoing upload.
        now = time.monotonic()
        self.uploads = {k: v for k, v in self.uploads.items() if v[1] > now}
        if upload_id:
            ticket = self.uploads.get(upload_id)
            if not ticket:
                raise HTTPException(404, MSG_NOT_FOUND)
            access = ticket[0]
        else:
            access = await self._current()
        for attempt in range(2):
            self._live()
            headers = {'Authorization': 'Bearer ' + access.token, 'Accept-Encoding': 'identity'}
            if media:
                headers['Content-Type'] = media
            # Only validated route components and whitelisted fields reach this point.
            # Construct a fresh request; no local headers, cookies, or redirects.
            req = httpx.Request(method, self.authority.url + '/sharing/v1/' + route,
                                params=params, content=data, headers=headers)
            response = await client.send(req, stream=True, follow_redirects=False)
            try:
                status = response.status_code
                if status == expected:
                    content = bytearray()
                    if response.headers.get('content-encoding', 'identity') != 'identity':
                        raise AuthorityUnavailable()
                    async for chunk in response.aiter_raw(65536):
                        if len(content) + len(chunk) > limit:
                            raise AuthorityUnavailable()
                        content.extend(chunk)
                    break
            finally:
                await response.aclose()
            if status != 401:
                if status in ERRORS:
                    raise HTTPException(status, ERRORS[status])
                raise AuthorityUnavailable()
            if attempt:
                raise AuthorityUnavailable()
            access = await self._current(rejected=access)
            if upload_id:
                self.uploads.pop(upload_id, None)
                # Explicit 401 means nothing was committed. Never replay an
                # ambiguous timeout or a failed completion with an unknown result.
                raise HTTPException(409, MSG_CONFLICT, headers={'X-FinEdu-Restart-Upload': '1'})
        self._live()
        if expected == 204:
            if route.endswith('/complete'):
                self.uploads.pop(upload_id, None)
            return Response(status_code=204)
        if download:
            return Response(bytes(content), media_type='application/octet-stream')
        try:
            body = json.loads(content)
            if not isinstance(body, dict):
                raise ValueError()
            if creating:
                uid = body.get('uploadId')
                if not isinstance(uid, str) or not ID_PATTERN.fullmatch(uid):
                    raise ValueError()
                self.uploads[uid] = (access, time.monotonic() + TICKET_TTL)
                body = {'uploadId': uid}
            elif not isinstance(body.get('items'), list):
                raise ValueError()
        except (ValueError, RecursionError):
            raise AuthorityUnavailable() from None
        return Response(json.dumps(body, separators=(',', ':'), ensure_ascii=False).encode(),
                        status_code=expected, media_type='application/json')
