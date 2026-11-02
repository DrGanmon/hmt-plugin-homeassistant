.PHONY: build test git-check audit
build:
	python3 tools/build.py
# Runs the rule selftest of the built bridge (make build first).
test:
	DOTNET_ROLL_FORWARD=Major ../local/toolchain/dotnet/dotnet ../local/build/ha-bridge/HaBridge.dll --selftest
git-check:
	python3 sdk/tools/git_guard.py --staged
audit:
	python3 sdk/tools/security_audit.py
