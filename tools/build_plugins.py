#!/usr/bin/env python3
"""Builds the hack-my-tizen plugin packages from this repository (docs/ARCHITECTURE.md).

  python3 tools/build_plugins.py [ambilight ...]

Compiles the plugin programs, assembles .local/plugin-src/<id>/ (plugin.json, bin/, res/) and signs
.local/plugins/<id>-<version>.hmtp with tools/build_plugin.py.
"""
import sys,json,shutil,hashlib
from common import ROOT,dotnet,environment,run
from build_plugin import build
from hdr_manifest import validate
def compile(project,name):
 out=ROOT/'.local/build'/name
 run([dotnet(),'build',ROOT/project,'-c','Release','-o',out,'--disable-build-servers','-p:RestoreConfigFile='+str(ROOT/'config/NuGet.offline.config')],environment(),'build-'+name+'.log')
 return out
def assemble(id):
 src=ROOT/'src/plugins'/id;dst=ROOT/'.local/plugin-src'/id
 if dst.exists():shutil.rmtree(dst)
 (dst/'bin').mkdir(parents=True);shutil.copy2(src/'plugin.json',dst/'plugin.json')
 return dst
def ambilight():
 dst=assemble('ambilight');out=compile('src/runner/HyperTizenRunner.csproj','runner')
 for n in ['HyperTizenRunner.dll','HyperTizenRunner.deps.json','HyperTizenRunner.runtimeconfig.json']:shutil.copy2(out/n,dst/'bin'/n)
 manifest=ROOT/'.local/hdr-separated-lut/profile.json'
 if manifest.exists():
  m=json.loads(manifest.read_text());validate(m)
  if hashlib.sha256((manifest.parent/'lut_lin_tables.3d').read_bytes()).hexdigest()!=m['raw_sha256']:raise ValueError('HDR table hash differs from manifest')
  (dst/'res').mkdir();shutil.copy2(manifest,dst/'res/hdr-tables.json')
 return build(dst)
# Every package is checked with the server's own parser (signature, manifest, paths, checksums) before it is used.
def verify(package):
 import subprocess
 code="const c=require('./src/helper/service/plugins.js'),fs=require('fs'),crypto=require('crypto');const p=c.parsePackage(fs.readFileSync(process.argv[1]),crypto.createPublicKey(fs.readFileSync(process.argv[2])));console.log('VERIFIED',p.plugin.id,p.plugin.version,p.files.length)"
 print(subprocess.run(['node','-e',code,str(package),str(ROOT/'.private/signing/plugin-signing.pub')],cwd=ROOT,check=True,capture_output=True,text=True).stdout.strip())
def homeassistant():
 dst=assemble('homeassistant');out=compile('src/plugins/homeassistant/bridge/HaBridge.csproj','ha-bridge')
 for n in ['HaBridge.dll','HaBridge.deps.json','HaBridge.runtimeconfig.json']:shutil.copy2(out/n,dst/'bin'/n)
 return build(dst)
def voice():
 dst=assemble('voice');out=compile('src/diagnostics/echo/EchoProbe.csproj','echo')
 for n in ['EchoProbe.dll','EchoProbe.deps.json','EchoProbe.runtimeconfig.json']:shutil.copy2(out/n,dst/'bin'/n)
 # The signed wake word app (tools/build_wake_package.py --variant model --distributor ui --runtime xnnpack).
 tpk=ROOT/'dist/HyperTizen-Native-Model-Test-ui-xnnpack.tpk'
 if not tpk.exists():raise SystemExit('wake word app missing: build it with tools/build_wake_package.py')
 (dst/'app').mkdir();shutil.copy2(tpk,dst/'app/wake.tpk')
 return build(dst)
PLUGINS={'ambilight':ambilight,'homeassistant':homeassistant,'voice':voice}
if __name__=='__main__':
 for id in sys.argv[1:] or PLUGINS:verify(PLUGINS[id]())
