# pack_server.ps1
# Packs server/ (excluding logs/) into build/server.zip and generates build/server.manifest.json
# Uses Python (available in Git Bash on Windows) since pwsh may not be in PATH.
# Usage: pwsh -File tools/pack_server.ps1  (or run via bash)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$rootDir = Split-Path -Parent $scriptDir

# Run the Python packer
$pythonCode = @"
import os, zipfile, hashlib, json, shutil

src = '/e/BSManager/BSInstances/1.40.8/Plugins/MultiplayerLocalHost/server'
bd = '/e/Bionic/Project/build'
os.makedirs(bd, exist_ok=True)

wd = os.path.join(bd, 'server_work')
if os.path.exists(wd): shutil.rmtree(wd)
os.makedirs(wd)

fp = sorted([f for f in os.listdir(src) if os.path.isfile(os.path.join(src, f)) and f != 'appsettings.json'])
for f in fp: shutil.copy2(os.path.join(src, f), os.path.join(wd, f))

zp = os.path.join(bd, 'server.zip')
if os.path.exists(zp): os.remove(zp)

with zipfile.ZipFile(zp, 'w', compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
    for f in fp: zf.write(os.path.join(wd, f), f)

mf = {'version': '1.0.0', 'files': {}}
for f in fp:
    with open(os.path.join(src, f), 'rb') as fh: data = fh.read()
    sha = hashlib.sha256(data).hexdigest()
    mf['files'][f] = {'size': len(data), 'sha256': sha}

mp = os.path.join(bd, 'server.manifest.json')
with open(mp, 'w', encoding='utf-8') as fh: json.dump(mf, fh, indent=2)

shutil.rmtree(wd)

zs = os.path.getsize(zp)
os_ = sum(os.path.getsize(os.path.join(src, f)) for f in fp)
print(f'DONE: zip={zs} orig={os_} ratio={zs/os_:.2%} files={len(fp)}')
for n, i in mf['files'].items(): print(f'  {n} sz={i["size"]} sha={i["sha256"][:16]}...')
"@

$env:PYTHONDONTWRITEBYTECODE = "1"
$result = python3 -c $pythonCode
Write-Host $result
