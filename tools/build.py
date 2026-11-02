#!/usr/bin/env python3
"""Builds the hack-my-tizen plugin package "homeassistant" (docs/ARCHITECTURE.md of hack-my-tizen-server).

  python3 tools/build.py

Compiles the bridge, assembles local/plugin-src/homeassistant/ (plugin.json, bin/) and signs
local/plugins/homeassistant-<version>.hmtp with sdk/tools/build_plugin.py.
"""
import shutil
import sys as _sys,pathlib as _pathlib;_sys.path.insert(0,str(_pathlib.Path(__file__).resolve().parents[1]/'sdk/tools'))
from common import ROOT,dotnet,environment,run,LOCAL,NUGET_CONFIG
from build_plugin import build,verify
def main():
 dst=LOCAL/'plugin-src/homeassistant'
 if dst.exists():shutil.rmtree(dst)
 (dst/'bin').mkdir(parents=True);shutil.copy2(ROOT/'plugin.json',dst/'plugin.json')
 # The repository's license (and notice) and the SDK's license (compiled in) travel with the package.
 for n in ['LICENSE','NOTICE']:
  if (ROOT/n).exists():shutil.copy2(ROOT/n,dst/n)
 shutil.copy2(ROOT/'sdk/LICENSE',dst/'LICENSE-hmt-sdk')
 out=LOCAL/'build/ha-bridge'
 run([dotnet(),'build',ROOT/'src/bridge/HaBridge.csproj','-c','Release','-o',out,'--disable-build-servers','-p:RestoreConfigFile='+str(NUGET_CONFIG)],environment(),'build-ha-bridge.log')
 for n in ['HaBridge.dll','HaBridge.deps.json','HaBridge.runtimeconfig.json']:shutil.copy2(out/n,dst/'bin'/n)
 verify(build(dst))
if __name__=='__main__':main()
