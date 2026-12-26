"""Publish TaskbarTemp to GitHub (no git needed): upload sources, README, release zip and update.json.

Usage:
    set GITHUB_TOKEN=...        (token with repo scope)
    python -X utf8 publish.py --notes "Что нового"

Steps:
  1. Build the package zip TaskbarTemp.zip from dist\\ (+ dist\\service) and packaging\\.
  2. Create/update the public repository nuuriii-code/taskbar-temp:
     README.md (with the direct download link), sources, install scripts, icons, screenshots.
  3. Create (or replace) the GitHub Release v<version> with assets:
     TaskbarTemp.zip         -> https://github.com/nuuriii-code/taskbar-temp/releases/latest/download/TaskbarTemp.zip
     update.json             -> https://github.com/nuuriii-code/taskbar-temp/releases/latest/download/update.json
  4. Check that the stable URLs are live and the zip SHA-256 matches update.json.
"""
from pathlib import Path
import argparse
import base64
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile

HERE = Path(__file__).parent
DEFAULT_REPO = 'nuuriii-code/taskbar-temp'
API = 'https://api.github.com'
UPLOADS = 'https://uploads.github.com'
ASSET_ZIP = 'TaskbarTemp.zip'
ASSET_MANIFEST = 'update.json'


def api(token, method, path, body=None, ok=(200, 201, 204), raw=False, base=API, content_type=None):
    data = body if raw else (json.dumps(body).encode('utf-8') if body is not None else None)
    headers = {
        'Authorization': 'Bearer ' + token,
        'Accept': 'application/vnd.github+json',
        'X-GitHub-Api-Version': '2022-11-28',
        'User-Agent': 'taskbar-temp-publish',
    }
    headers['Content-Type'] = content_type if raw and content_type else 'application/json'
    request = urllib.request.Request(base + path, data=data, method=method, headers=headers)
    try:
        with urllib.request.urlopen(request, timeout=180) as response:
            payload = response.read()
            if raw:
                return response.status, None
            return response.status, (json.loads(payload) if payload else None)
    except urllib.error.HTTPError as error:
        payload = error.read()
        text = payload.decode('utf-8', 'replace')
        if error.code in ok:
            try:
                return error.code, (json.loads(payload) if payload else None)
            except ValueError:
                return error.code, None
        raise SystemExit(f'GitHub API {method} {path} failed: {error.code} {text[:500]}')


def read_token():
    token = (os.environ.get('GITHUB_TOKEN') or os.environ.get('GH_TOKEN') or '').strip()
    if token:
        return token
    for candidate in (Path(os.environ.get('LOCALAPPDATA', '')) / 'Temp' / 'opencode' / 'gh-token.txt',
                      HERE / '.gh-token'):
        try:
            if candidate.is_file():
                token = candidate.read_text(encoding='utf-8').strip()
                if token:
                    return token
        except OSError:
            pass
    raise SystemExit('Нужен GITHUB_TOKEN (или GH_TOKEN) с правом repo')


def read_version():
    text = (HERE / 'src' / 'TaskbarTemp' / 'TaskbarTemp.csproj').read_text(encoding='utf-8')
    match = re.search(r'<Version>([^<]+)</Version>', text)
    if not match:
        raise SystemExit('В TaskbarTemp.csproj не найдена <Version>')
    return match.group(1).strip()


def build_package(version, notes):
    dist = HERE / 'dist'
    service = dist / 'service'
    if not (dist / 'TaskbarTemp.exe').is_file():
        raise SystemExit('Сначала publish виджета: dotnet publish ... -o dist')
    if not (service / 'TaskbarTempService.exe').is_file():
        raise SystemExit('Сначала publish службы: dotnet publish ... -o dist\\service')

    stage_root = HERE / 'release' / '_stage' / f'TaskbarTemp-{version}'
    if stage_root.exists():
        import shutil
        shutil.rmtree(stage_root)
    payload = stage_root / 'payload'
    payload.mkdir(parents=True)
    for item in dist.iterdir():
        if item.name.lower() == 'service' or item.is_dir():
            continue
        (payload / item.name).write_bytes(item.read_bytes())
    service_target = payload / 'service'
    service_target.mkdir()
    for item in service.iterdir():
        if item.is_file():
            (service_target / item.name).write_bytes(item.read_bytes())
    for name in ('start_taskbar_temp.cmd',):
        (payload / name).write_bytes((HERE / 'packaging' / name).read_bytes())
    (stage_root / 'install.ps1').write_bytes((HERE / 'packaging' / 'install.ps1').read_bytes())
    (stage_root / 'install.cmd').write_bytes((HERE / 'packaging' / 'install.cmd').read_bytes())
    (stage_root / 'temp.ico').write_bytes((HERE / 'packaging' / 'temp.ico').read_bytes())
    readme_src = HERE / 'README.txt'
    if readme_src.is_file():
        (stage_root / 'README.txt').write_bytes(readme_src.read_bytes())

    zip_path = HERE / 'release' / ASSET_ZIP
    if zip_path.exists():
        zip_path.unlink()
    print(f'упаковка {zip_path.name} ({version})...')
    with zipfile.ZipFile(zip_path, 'w', zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
        for path in sorted(stage_root.rglob('*')):
            if path.is_file():
                archive.write(path, path.relative_to(stage_root.parent).as_posix())
    return zip_path


def make_manifest(version, zip_path, owner, repo, notes):
    data = zip_path.read_bytes()
    sha = hashlib.sha256(data).hexdigest()
    manifest = {
        'version': version,
        'url': f'https://github.com/{owner}/{repo}/releases/latest/download/{ASSET_ZIP}',
        'sha256': sha,
        'size': len(data),
        'notes': notes,
    }
    path = HERE / 'release' / ASSET_MANIFEST
    path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(f'{zip_path.name}: {len(data):,} байт, SHA-256 {sha}')
    return manifest, path


def repo_files(owner, repo):
    """Files uploaded to the repository (sources, README, docs). dist/bin/obj/release zips excluded."""
    files = []
    root_files = [
        'README.md', '.gitignore', 'publish.py', 'install_autostart.ps1', 'uninstall_autostart.ps1',
        'make_icon.ps1', 'SECURITY.md', 'release/update.json', 'README.txt',
    ]
    for name in root_files:
        path = HERE / name
        if path.is_file():
            files.append((name, path))
    for folder in ('src', 'packaging', 'assets', 'docs'):
        base = HERE / folder
        if not base.exists():
            continue
        for path in sorted(base.rglob('*')):
            if not path.is_file():
                continue
            rel = path.relative_to(HERE)
            if set(rel.parts) & {'bin', 'obj'}:
                continue
            if rel.suffix.lower() in {'.dll', '.exe', '.pdb', '.cache'}:
                continue
            files.append((rel.as_posix(), path))
    return files


def ensure_repo(token, owner, repo):
    status, info = api(token, 'GET', f'/repos/{owner}/{repo}', ok=(200, 404))
    if status == 404:
        _, info = api(token, 'POST', '/user/repos', {
            'name': repo,
            'description': 'Температуры CPU и GPU на панели задач Windows: виджет без прав администратора, служба датчиков, график, трей, автообновление',
            'homepage': f'https://github.com/{owner}/{repo}#readme',
            'private': False,
            'has_issues': True,
            'has_wiki': False,
            'auto_init': False,
        })
        print('репозиторий создан:', info['html_url'])
    else:
        print('репозиторий:', info['html_url'])
    return info


def push_files(token, owner, repo, files, message):
    status, ref = api(token, 'GET', f'/repos/{owner}/{repo}/git/ref/heads/main', ok=(200, 404, 409, 422))
    parent = None
    base_tree = None
    if status != 200:
        # Пустой репозиторий: первый коммит через Contents API создаёт ветку main.
        readme = (HERE / 'README.md').read_bytes()
        api(token, 'PUT', f'/repos/{owner}/{repo}/contents/README.md', {
            'message': 'Начальный коммит',
            'content': base64.b64encode(readme).decode('ascii'),
            'branch': 'main',
        })
        status, ref = api(token, 'GET', f'/repos/{owner}/{repo}/git/ref/heads/main')
    if status == 200:
        parent = ref['object']['sha']
        _, parent_commit = api(token, 'GET', f'/repos/{owner}/{repo}/git/commits/{parent}')
        base_tree = parent_commit['tree']['sha']

    # Уже загруженные файлы с тем же содержимым не перезаливаем: берём их sha из текущего дерева.
    existing_blobs = {}
    if base_tree:
        _, existing_tree = api(token, 'GET', f'/repos/{owner}/{repo}/git/trees/{base_tree}?recursive=1')
        existing_blobs = {item['path']: item['sha'] for item in existing_tree.get('tree', [])
                          if item.get('type') == 'blob'}

    tree = []
    uploaded = 0
    for relative, path in files:
        data = path.read_bytes()
        blob_sha = 'sha256:' + hashlib.sha256(data).hexdigest()
        if existing_blobs.get(relative) == blob_sha:
            tree.append({'path': relative, 'mode': '100644', 'type': 'blob', 'sha': blob_sha})
            continue
        _, blob = api(token, 'POST', f'/repos/{owner}/{repo}/git/blobs',
                      {'content': base64.b64encode(data).decode('ascii'), 'encoding': 'base64'})
        uploaded += 1
        tree.append({'path': relative, 'mode': '100644', 'type': 'blob', 'sha': blob['sha']})

    body = {'tree': tree}
    if base_tree:
        body['base_tree'] = base_tree
        local_paths = {item['path'] for item in tree}
        for path_name, sha in existing_blobs.items():
            if path_name not in local_paths:
                tree.append({'path': path_name, 'mode': '100644', 'type': 'blob', 'sha': None})
    _, new_tree = api(token, 'POST', f'/repos/{owner}/{repo}/git/trees', body)
    if base_tree and new_tree['sha'] == base_tree:
        print('файлы репозитория не изменились')
        return False
    commit_body = {'message': message, 'tree': new_tree['sha']}
    if parent:
        commit_body['parents'] = [parent]
    _, commit = api(token, 'POST', f'/repos/{owner}/{repo}/git/commits', commit_body)
    if parent:
        api(token, 'PATCH', f'/repos/{owner}/{repo}/git/refs/heads/main', {'sha': commit['sha'], 'force': True})
    else:
        api(token, 'POST', f'/repos/{owner}/{repo}/git/refs', {'ref': 'refs/heads/main', 'sha': commit['sha']})
    print(f'файлов: {len(files)} (новых blob: {uploaded}), коммит {commit["sha"][:10]}')
    return True


def upload_asset(token, owner, repo, release_id, name, path, content_type):
    query = urllib.parse.urlencode({'name': name})
    url = f'{UPLOADS}/repos/{owner}/{repo}/releases/{release_id}/assets?{query}'
    curl = shutil.which('curl.exe') or shutil.which('curl')
    if curl:
        # Большой zip (сотни МБ) через urllib на Windows обрывается по таймауту
        # записи — curl.exe с --data-binary держит соединение надёжнее.
        result = subprocess.run(
            [curl, '-sS', '--ssl-no-revoke', '--max-time', '600', '-X', 'POST',
             '-H', 'Authorization: Bearer ' + token,
             '-H', 'Accept: application/vnd.github+json',
             '-H', 'Content-Type: ' + content_type,
             '--data-binary', '@' + str(path),
             '-w', '\n%{http_code}', url],
            capture_output=True, text=True, encoding='utf-8', errors='replace')
        body = result.stdout or ''
        code = body.rsplit('\n', 1)[-1].strip()
        if result.returncode != 0 or code not in ('200', '201'):
            raise SystemExit(f'upload {name} failed: curl rc={result.returncode} http={code} {result.stderr[:300]}')
        print(f'загружен ассет {name} ({path.stat().st_size:,} байт)')
        return
    api(token, 'POST', f'/repos/{owner}/{repo}/releases/{release_id}/assets?{query}',
        body=path.read_bytes(), raw=True, base=UPLOADS, content_type=content_type)


def publish_release(token, owner, repo, version, zip_path, manifest_path, notes):
    tag = f'v{version}'
    status, existing = api(token, 'GET', f'/repos/{owner}/{repo}/releases/tags/{tag}', ok=(200, 404))
    if status == 200 and existing:
        api(token, 'DELETE', f'/repos/{owner}/{repo}/releases/{existing["id"]}')
        api(token, 'DELETE', f'/repos/{owner}/{repo}/git/refs/tags/{tag}', ok=(204, 404, 422))
        print('старый релиз', tag, 'удалён')
    download = f'https://github.com/{owner}/{repo}/releases/latest/download/{ASSET_ZIP}'
    body = (notes + f'\n\n**Скачать:** {download}\n').strip()
    _, release = api(token, 'POST', f'/repos/{owner}/{repo}/releases', {
        'tag_name': tag,
        'target_commitish': 'main',
        'name': f'TaskbarTemp {version}',
        'body': body,
        'draft': False,
        'prerelease': False,
    })
    print('создан релиз:', release['html_url'])
    upload_asset(token, owner, repo, release['id'], ASSET_ZIP, zip_path, 'application/zip')
    upload_asset(token, owner, repo, release['id'], ASSET_MANIFEST, manifest_path, 'application/json')
    print(f'загружены {ASSET_ZIP} и {ASSET_MANIFEST}')
    return release


def wait_for_live(owner, repo, manifest, timeout=120):
    base = f'https://github.com/{owner}/{repo}/releases/latest/download/'
    deadline = time.time() + timeout
    last = ''
    while time.time() < deadline:
        try:
            req = urllib.request.Request(base + ASSET_MANIFEST + '?t=' + str(time.time()),
                                         headers={'User-Agent': 'taskbar-temp-publish', 'Cache-Control': 'no-cache'})
            with urllib.request.urlopen(req, timeout=30) as response:
                live = json.loads(response.read().decode('utf-8'))
            if live.get('version') != manifest['version'] or live.get('sha256') != manifest['sha256']:
                last = 'update.json ещё старый (CDN)'
                time.sleep(5)
                continue
            req = urllib.request.Request(base + ASSET_ZIP + '?t=' + str(time.time()),
                                         headers={'User-Agent': 'taskbar-temp-publish', 'Cache-Control': 'no-cache'})
            with urllib.request.urlopen(req, timeout=180) as response:
                digest = hashlib.sha256()
                total = 0
                while True:
                    chunk = response.read(512 * 1024)
                    if not chunk:
                        break
                    digest.update(chunk)
                    total += len(chunk)
            if digest.hexdigest() == manifest['sha256']:
                print(f'live: update.json и {ASSET_ZIP} ({total:,} байт) доступны по стабильным ссылкам')
                return True
            last = f'SHA-256 не совпал ({digest.hexdigest()[:12]})'
        except Exception as error:  # noqa: BLE001
            last = str(error)
        time.sleep(5)
    print(f'внимание: не удалось подтвердить живые ссылки за {timeout} с: {last}')
    return False


def main():
    parser = argparse.ArgumentParser(description='Опубликовать TaskbarTemp на GitHub (репозиторий + релиз + update.json)')
    parser.add_argument('--notes', '-n', default='', help='Что нового в версии')
    parser.add_argument('--repo', default=DEFAULT_REPO, help='owner/repo')
    parser.add_argument('--files-only', action='store_true', help='только залить файлы, без релиза')
    parser.add_argument('--skip-build', action='store_true', help='использовать готовый release/TaskbarTemp.zip')
    parser.add_argument('--timeout', type=int, default=120)
    args = parser.parse_args()

    token = read_token()
    owner, repo = args.repo.strip('/').split('/', 1)
    version = read_version()
    notes = (args.notes or '').strip() or f'Обновление TaskbarTemp до версии {version}.'

    ensure_repo(token, owner, repo)

    zip_path = HERE / 'release' / ASSET_ZIP
    if not args.skip_build:
        zip_path = build_package(version, notes)
    if not zip_path.is_file():
        raise SystemExit(f'Нет {zip_path}')
    manifest, manifest_path = make_manifest(version, zip_path, owner, repo, notes)

    # Сначала файлы и README (коммит в main), затем релиз: GitHub не даёт
    # создать релиз в пустом репозитории.
    files = repo_files(owner, repo)
    push_files(token, owner, repo, files, f'TaskbarTemp {version}: исходники, README, обновление')

    if not args.files_only:
        publish_release(token, owner, repo, version, zip_path, manifest_path, notes)
        wait_for_live(owner, repo, manifest, timeout=args.timeout)
    print('готово:', f'https://github.com/{owner}/{repo}')


if __name__ == '__main__':
    main()
