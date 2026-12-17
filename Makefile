NPON_CONFIG ?= Release
NPON_MODE ?= all
NPON_VERSION ?=

.PHONY: help pack verify verify-feed verify-project verify-hygiene install-hooks clean

help:
	@echo "NpOn.Net.All Cross-Platform Targets:"
	@echo "  make pack            - Topological pack: NpOn.Core -> NpOn.Core.Infras & NpOn.Platform"
	@echo "  make verify          - Run hygiene + feed mode + project-ref mode across all 4 repos"
	@echo "  make verify-feed     - Verify NuGet feed mode (UseLocalProjectReferences=false)"
	@echo "  make verify-project  - Verify local project-ref mode (UseLocalProjectReferences=true)"
	@echo "  make verify-hygiene  - Run script syntax, LF line-ending, and path hygiene checks"
	@echo "  make install-hooks   - Configure git core.hooksPath=.githooks"
	@echo "  make clean           - Remove local .npon/packages feed cache"

pack:
	@if [ -n "$(NPON_VERSION)" ]; then \
		bash ./scripts/pack-feed.sh --configuration "$(NPON_CONFIG)" --version "$(NPON_VERSION)"; \
	else \
		bash ./scripts/pack-feed.sh --configuration "$(NPON_CONFIG)"; \
	fi

verify:
	@if [ -n "$(NPON_VERSION)" ]; then \
		bash ./scripts/verify-workspace.sh --mode "$(NPON_MODE)" --configuration "$(NPON_CONFIG)" --version "$(NPON_VERSION)"; \
	else \
		bash ./scripts/verify-workspace.sh --mode "$(NPON_MODE)" --configuration "$(NPON_CONFIG)"; \
	fi

verify-feed:
	@bash ./scripts/verify-workspace.sh --mode feed --configuration "$(NPON_CONFIG)"

verify-project:
	@bash ./scripts/verify-workspace.sh --mode project --configuration "$(NPON_CONFIG)"

verify-hygiene:
	@bash ./scripts/verify-workspace.sh --mode hygiene

install-hooks:
	@git config core.hooksPath .githooks
	@chmod +x .githooks/pre-push scripts/*.sh

clean:
	@rm -rf .npon/packages
