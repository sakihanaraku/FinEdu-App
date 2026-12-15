"""Raw HTTP checks against a real uvicorn socket.

The in-process ASGI tests cannot see transfer framing, so the chunked-body guard is
verified here through h11.
"""
import json
import socket
import threading
import time
import unittest

import httpx
import uvicorn

from backend.api import create_app


class EmptyVault:
    def load(self):
        return None

    def replace(self, key, remember):
        pass


class FramingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        app = create_app('test-session', EmptyVault())
        config = uvicorn.Config(app, host='127.0.0.1', port=0, log_level='critical',
                                access_log=False, ws='none', proxy_headers=False)
        cls.server = uvicorn.Server(config)
        cls.thread = threading.Thread(target=cls.server.run, daemon=True)
        cls.thread.start()
        deadline = time.monotonic() + 10
        while not cls.server.started and time.monotonic() < deadline:
            time.sleep(0.02)
        if not cls.server.started:
            raise RuntimeError('uvicorn did not start')
        cls.port = cls.server.servers[0].sockets[0].getsockname()[1]

    @classmethod
    def tearDownClass(cls):
        cls.server.should_exit = True
        cls.thread.join(5)

    def request(self, method, path, headers, body=b''):
        head = f'{method} {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n'
        head += ''.join(f'{key}: {value}\r\n' for key, value in headers.items()) + '\r\n'
        with socket.create_connection(('127.0.0.1', self.port), timeout=5) as sock:
            sock.sendall(head.encode() + body)
            chunks = []
            while data := sock.recv(65536):
                chunks.append(data)
        return b''.join(chunks)

    def test_chunked_with_small_declared_length_is_rejected(self):
        raw = self.request('POST', '/jobs', {
            'X-FinEdu-Session': 'test-session',
            'Content-Length': '10',
            'Transfer-Encoding': 'chunked',
        }, b'0\r\n\r\n')
        self.assertTrue(raw.startswith(b'HTTP/1.1 413'), raw[:80])
        self.assertIn(b'cache-control: no-store', raw.lower())

    def test_plain_chunked_is_rejected(self):
        raw = self.request('POST', '/jobs', {
            'X-FinEdu-Session': 'test-session',
            'Transfer-Encoding': 'chunked',
        }, b'0\r\n\r\n')
        self.assertTrue(raw.startswith(b'HTTP/1.1 413'), raw[:80])

    def test_post_body_cap_boundary(self):
        payload = json.dumps({'mode': 'quiz', 'prompt': 'x', 'model': 'm', 'effort': 'none'}).encode()
        body = payload + b' ' * (200_000 - len(payload))
        # At exactly 200_000 bytes the body reaches the handler, which rejects the missing key.
        raw = self.request('POST', '/jobs', {
            'X-FinEdu-Session': 'test-session',
            'Content-Type': 'application/json',
            'Content-Length': str(len(body)),
        }, body)
        self.assertTrue(raw.startswith(b'HTTP/1.1 409'), raw[:120])
        self.assertIn(b'cache-control: no-store', raw.lower())
        # One byte over the cap is rejected from the declared length before the body is buffered.
        raw = self.request('POST', '/jobs', {
            'X-FinEdu-Session': 'test-session',
            'Content-Type': 'application/json',
            'Content-Length': '200001',
        })
        self.assertTrue(raw.startswith(b'HTTP/1.1 413'), raw[:120])

    def test_plain_request_still_works(self):
        raw = self.request('GET', '/status', {'X-FinEdu-Session': 'test-session'})
        self.assertTrue(raw.startswith(b'HTTP/1.1 200'), raw[:80])
        self.assertIn(b'"configured":false', raw.replace(b' ', b''))
