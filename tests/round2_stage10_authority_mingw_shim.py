import importlib, os, sys, unittest
from pathlib import Path
exe = Path(os.environ['ROUND2_MINGW_AUTHORITY_EXE'])
assert exe.is_file(), exe
mod = importlib.import_module('tests.test_online_authority_c')
mod.EXE = exe
mod._BUILT = True
print('shim: patched module-level EXE to', exe, flush=True)
suite = unittest.defaultTestLoader.loadTestsFromModule(mod)
result = unittest.TextTestRunner(verbosity=2, stream=sys.stdout).run(suite)
print('SHIM_RESULT tests=%d failures=%d errors=%d skipped=%d' % (result.testsRun, len(result.failures), len(result.errors), len(result.skipped)))
sys.exit(0 if result.wasSuccessful() else 1)
