# BeagleTerm SDK Monorepo
# Build, test, and manage all SDK libraries from one place

.PHONY: all build test clean help \
	go-build go-test go-clean \
	dotnet-build dotnet-test dotnet-clean \
	java-build java-test java-clean \
	ts-build ts-test ts-clean \
	c-build c-test c-clean \
	python-build python-test python-clean \
	demo-run

all: build

# === Aggregate targets ===

build: go-build dotnet-build java-build ts-build c-build python-build
	@echo "All SDKs built successfully."

test: go-test dotnet-test java-test ts-test c-test python-test
	@echo "All SDK tests passed."

clean: go-clean dotnet-clean java-clean ts-clean c-clean python-clean
	@echo "All SDKs cleaned."

# === Go ===

go-build:
	cd go && go build ./...

go-test:
	cd go && go test -v ./...

go-clean:
	cd go && go clean -cache

# === .NET ===

dotnet-build:
	cd dotnet/BeagleTerm.Sdk && dotnet build

dotnet-test:
	cd dotnet && dotnet test

dotnet-clean:
	cd dotnet/BeagleTerm.Sdk && dotnet clean

# === Java ===

java-build:
	cd java && ./gradlew build -x test

java-test:
	cd java && ./gradlew test

java-clean:
	cd java && ./gradlew clean

# === TypeScript ===

ts-build:
	cd typescript && npm run build

ts-test:
	cd typescript && npm test

ts-clean:
	cd typescript && rm -rf dist node_modules

# === C ===

c-build:
	cd c && mkdir -p build && cd build && cmake .. && make

c-test:
	cd c/build && ctest --verbose

c-clean:
	rm -rf c/build

# === Python ===

python-build:
	cd python && python -m py_compile beagleterm/__init__.py

python-test:
	cd python && python -m pytest tests/ -v 2>/dev/null || python -m unittest discover -s tests -v

python-clean:
	cd python && find . -type d -name __pycache__ -exec rm -rf {} + 2>/dev/null; true
	cd python && rm -rf dist *.egg-info .pytest_cache

# === Demo ===

demo-run:
	cd demo/beagle-stats && python main.py

# === Help ===

help:
	@echo "BeagleTerm SDK Monorepo"
	@echo ""
	@echo "Aggregate targets:"
	@echo "  make build    - Build all SDKs"
	@echo "  make test     - Test all SDKs"
	@echo "  make clean    - Clean all build artifacts"
	@echo ""
	@echo "Per-language targets:"
	@echo "  make go-build / go-test / go-clean"
	@echo "  make dotnet-build / dotnet-test / dotnet-clean"
	@echo "  make java-build / java-test / java-clean"
	@echo "  make ts-build / ts-test / ts-clean"
	@echo "  make c-build / c-test / c-clean"
	@echo "  make python-build / python-test / python-clean"
	@echo ""
	@echo "Demo:"
	@echo "  make demo-run - Run the beagle-stats demo app"
