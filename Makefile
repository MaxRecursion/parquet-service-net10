export DOTNET_ROOT=$(CURDIR)/.tools/dotnet
export DOTNET_CLI_HOME=$(CURDIR)/.tools/dotnet-home
export NUGET_PACKAGES=$(CURDIR)/.tools/nuget
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_MULTILEVEL_LOOKUP=0
export DOTNET_CLI_USE_MSBUILD_SERVER=0
export MSBUILDDISABLENODEREUSE=1
export TMPDIR=$(CURDIR)/.tools/tmp
export NUGET_HTTP_CACHE_PATH=$(CURDIR)/.tools/http
export NUGET_PLUGINS_CACHE_PATH=$(CURDIR)/.tools/plugins
DOTNET=$(CURDIR)/.tools/dotnet/dotnet

.PHONY: tools restore lint test check build
tools:
	bash scripts/install_tools.sh
restore:
	$(DOTNET) restore --locked-mode
lint:
	$(DOTNET) format --verify-no-changes --no-restore
	$(DOTNET) build --no-restore -warnaserror
test:
	$(DOTNET) test --project tests/ParquetService.Tests --no-restore
check: lint test
	bash tests/proof_scripts.sh
# Colima also ships with the classic Docker client, which lacks automatic platform args.
build:
	@if docker buildx version >/dev/null 2>&1; then \
		docker build -t parquet-net10:local .; \
	else \
		arch=$$(docker version --format '{{.Server.Arch}}') && \
		docker build --build-arg BUILDPLATFORM=linux/$$arch --build-arg TARGETARCH=$$arch -t parquet-net10:local .; \
	fi

COMPOSE = $(shell if docker compose version >/dev/null 2>&1; then echo docker compose; else echo docker-compose; fi)

.PHONY: integration up down
integration: build
	COMPOSE="$(COMPOSE)" bash scripts/integration.sh
up: build
	$(COMPOSE) -p parquet-net10 up -d --no-build --wait api worker housekeeper otel-lgtm
down:
	$(COMPOSE) -p parquet-net10 down

.PHONY: proof
proof: build
	COMPOSE="$(COMPOSE)" bash scripts/integration.sh "$(PROOF)"
