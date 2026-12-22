"""Import alias for the ``authority-py`` implementation package.

Python import statements cannot contain a hyphen, so the backend and tests
import the package as ``authority_py`` while its directory stays
``authority-py``. The CLI still runs as ``python -m authority-py``.
"""
from pathlib import Path as _Path

__path__ = [str(_Path(__file__).resolve().parent.parent / 'authority-py')]
