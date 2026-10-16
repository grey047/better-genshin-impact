import argparse
import hashlib
import tempfile
from pathlib import Path

from deploy import deploy, patch_source


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--baseline', required=True)
    args = parser.parse_args()
    source = Path(args.baseline).read_text(encoding='utf-8-sig')
    patched = patch_source(source)
    assert patch_source(patched) == patched, 'Patch is not idempotent'
    for marker in ('    // OCR模式 对应',):
        assert source[source.index(marker):] == patched[patched.index(marker):], 'Other login modes changed'
    start = 'function normalizeAccountOcrText'
    end = '// 切换账号OCR模式'
    assert source[source.index(start):source.index(end, source.index(start))] == patched[patched.index(start):patched.index(end, patched.index(start))]
    assert 'u.matchUserRelaxed' in patched
    with tempfile.TemporaryDirectory(prefix='bettergi-account-component-') as temporary:
        runtime = Path(temporary)
        folder = runtime / 'User/JsScript/SwitchAccountMultipleMode'
        folder.mkdir(parents=True)
        main_path = folder / 'main.js'
        main_path.write_text(source, encoding='utf-8')
        sentinel = folder / 'private-settings.json'
        sentinel.write_text('{"preserve": true}', encoding='utf-8')
        original = sentinel.read_bytes()
        first = deploy(runtime)
        second = deploy(runtime)
        assert second['changed'] is False
        assert first['mainSha256'] == second['mainSha256']
        assert hashlib.sha256((folder / 'utils/account-flow.js').read_bytes()).hexdigest() == first['moduleSha256']
        assert sentinel.read_bytes() == original
    print('Patch idempotence, other login modes, OCR normalization and deployment preservation passed.')


if __name__ == '__main__':
    main()
