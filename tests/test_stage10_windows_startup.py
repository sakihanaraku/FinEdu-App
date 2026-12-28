"""Targeted regression for the Windows uvicorn startup WMI block.

uvicorn 0.38 calls platform.system() for every caller-provided socket in
Server.startup.  On Windows Python 3.12 that can enter platform._wmi_query;
the local backend must not take that path.  Only uvicorn.server's module-local
platform name is replaced; the stdlib module and the socket/auth are intact.
"""
from __future__ import annotations

import contextlib
import io
import platform
import socket
import sys
import unittest
from unittest import mock

import uvicorn.server

from backend import __main__ as backend_main


@unittest.skipUnless(sys.platform == 'win32', 'Windows-specific uvicorn startup regression')
class WindowsUvicornStartupPlatformTests(unittest.TestCase):
    def test_proxy_is_module_local_and_forwards_other_attributes(self):
        original = uvicorn.server.platform
        original_system = platform.system
        try:
            backend_main._avoid_windows_wmi_in_uvicorn()
            proxy = uvicorn.server.platform
            self.assertIsInstance(proxy, backend_main._WindowsServerPlatform)
            self.assertIsNot(proxy, platform)
            self.assertIs(sys.modules['platform'], platform)
            self.assertIs(platform.system, original_system)
            with mock.patch.object(platform, 'system', side_effect=AssertionError('WMI path called')):
                self.assertEqual(proxy.system(), 'Windows')
                self.assertEqual(proxy.python_version(), platform.python_version())
                self.assertEqual(proxy.python_implementation(), platform.python_implementation())
            # A second startup in this process must keep the same local proxy.
            backend_main._avoid_windows_wmi_in_uvicorn()
            self.assertIs(uvicorn.server.platform, proxy)
        finally:
            uvicorn.server.platform = original
        self.assertIs(uvicorn.server.platform, original)
        self.assertIs(platform.system, original_system)

    def test_main_installs_proxy_before_server_run_and_keeps_socket(self):
        original = uvicorn.server.platform
        seen = {}

        class NoopThread:
            def __init__(self, *args, **kwargs):
                pass

            def start(self):
                pass

        class FakeServer:
            def __init__(self, config):
                self.should_exit = False

            def run(self, sockets=None):
                seen['ran'] = True
                seen['system'] = uvicorn.server.platform.system()  # must not hit WMI
                seen['sockets'] = list(sockets or [])
                seen['proxy'] = isinstance(uvicorn.server.platform, backend_main._WindowsServerPlatform)

        try:
            with mock.patch.object(platform, 'system', side_effect=AssertionError('WMI path called')), \
                 mock.patch.object(backend_main, 'AccountStore', return_value=mock.Mock()), \
                 mock.patch.object(backend_main, 'managed_authority', return_value=None), \
                 mock.patch.object(backend_main, 'create_app', return_value=object()), \
                 mock.patch.object(backend_main, 'Vault', return_value=object()), \
                 mock.patch.object(backend_main, 'secrets') as secrets_mock, \
                 mock.patch.object(backend_main.uvicorn, 'Config', return_value=object()), \
                 mock.patch.object(backend_main.uvicorn, 'Server', FakeServer), \
                 mock.patch.object(backend_main.threading, 'Thread', NoopThread), \
                 contextlib.redirect_stdout(io.StringIO()) as announced:
                secrets_mock.token_urlsafe.return_value = 'stage10-regression-session'
                backend_main.main()
            self.assertTrue(seen.get('ran'))
            self.assertEqual(seen.get('system'), 'Windows')
            self.assertTrue(seen.get('proxy'))
            self.assertEqual(len(seen.get('sockets', [])), 1)
            self.assertIsInstance(seen['sockets'][0], socket.socket)
            self.assertIn('"port":', announced.getvalue())
        finally:
            uvicorn.server.platform = original
        self.assertIs(uvicorn.server.platform, original)


if __name__ == '__main__':
    unittest.main()
