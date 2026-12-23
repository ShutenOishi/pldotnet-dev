# Makefile for PL/.NET

UNAME = $(shell uname)
PYTHON ?= python3
SED ?= sed
DBUSER ?= postgres

# PGXS build for Unix hosts. Use CMake on Windows.
PG_CONFIG ?= pg_config
DOTNET_ROOT ?= $(shell dirname "$$(realpath "$$(command -v dotnet)")")
DOTNET_RID ?= $(shell dotnet --info | awk '/RID:/ {print $$2; exit}')
DOTNET_HOSTDIR ?= $(lastword $(sort $(wildcard $(DOTNET_ROOT)/packs/Microsoft.NETCore.App.Host.$(DOTNET_RID)/11.*/runtimes/$(DOTNET_RID)/native)))
READY_TO_RUN ?= true
PUBLISH_FLAGS = -m:1 -c Release -r $(DOTNET_RID) --no-self-contained -p:PublishReadyToRun=$(READY_TO_RUN)
PKG_LIBDIR = $(shell $(PG_CONFIG) --pkglibdir)

MODULE_big = pldotnet
EXTENSION = pldotnet
DATA = pldotnet--0.9.sql pldotnet--0.10.sql pldotnet--0.9--0.10.sql pldotnet--0.11.sql pldotnet--0.10--0.11.sql pldotnet--0.11--0.12.sql
DOCS = LICENSE NOTICE check-install.sql

OBJS = src/pldotnet_hostfxr.o src/pldotnet.o src/pldotnet_conversions.o src/pldotnet_main.o src/pldotnet_spi.o

PG_CPPFLAGS = -I"$(DOTNET_HOSTDIR)"
SHLIB_LINK = "$(DOTNET_HOSTDIR)/libnethost.a" -lstdc++
ifeq ($(UNAME), Linux)
	SHLIB_LINK += -ldl
endif

CURRENT_DIR = $(shell pwd)
PGXS := $(shell $(PG_CONFIG) --pgxs)
include $(PGXS)
docmoduledir = pldotnet

pldotnet-install: install
	dotnet publish dotnet_src/PlDotNET.csproj $(PUBLISH_FLAGS) -f net10.0 -o "$(DESTDIR)$(PKG_LIBDIR)/pldotnet-managed/net10.0"
	dotnet publish dotnet_src/PlDotNET.csproj $(PUBLISH_FLAGS) -f net11.0 -o "$(DESTDIR)$(PKG_LIBDIR)/pldotnet-managed/net11.0"

pldotnet-uninstall: uninstall
	rm -rf "$(DESTDIR)$(PKG_LIBDIR)/pldotnet-managed"

pldotnet-build-debian-packages:
	$(MAKE) documentation
	rm -f debian/packages/postgresql-*-pldotnet_*.deb
	pg_buildext updatecontrol
	debuild -b -uc -us --lintian-opts --suppress-tags=initial-upload-closes-no-bugs,custom-library-search-path --profile debian
	mkdir -p debian/packages
	cp ../postgresql-*-pldotnet_*.deb debian/packages/
	rm -rf ../postgresql-*-pldotnet_*.deb

cpplint:
	cpplint --filter=-readability/casting,-build/include_subdir,-runtime/int,-runtime/printf,-build/header_guard src/*.c src/*.h

documentation:
	doxygen docs/Doxyfile

clean-docker:
	# These might fail if there are no containers and/or images
	# first you remove the containers
	-docker ps -a|grep -v CREATED|awk '{print $$1}'| xargs docker rm
	# second, you remove the images
	-docker images|grep -v CREATED|awk '{print $$3}'| xargs docker rmi
	rm -rf postgres-data

pldotnet-ubuntu:
	docker-compose run --rm pldotnet-ubuntu22 bash

pldotnet-postgres:
	$(MAKE) clean
	$(MAKE)
	$(MAKE) pldotnet-install
	sudo -u $(DBUSER) psql

build-package:
	docker-compose up pldotnet-build | tee package-build-log.txt

build-package-bash:
	$(MAKE) build-package
	docker-compose run --rm pldotnet-build bash

build-package-arm:
	docker-compose up pldotnet-build-arm | tee package-build-arm-log.txt

build-package-arm-bash:
	$(MAKE) build-package-arm
	docker-compose run --rm pldotnet-build-arm bash

pre-tests-script:
	dotnet build $(CURRENT_DIR)/tests/csharp/DotNetTestProject -c Release
	for tfm in net10.0 net11.0; do \
		install -D -m 644 "tests/csharp/DotNetTestProject/bin/Release/$$tfm/CSharpTest.dll" \
		    "$(DESTDIR)$(PKG_LIBDIR)/pldotnet-managed/$$tfm/assemblies/CSharpTest.dll" || exit 1; \
	done
	mkdir -p automated_test_results
	find automated_test_results -mindepth 1 -delete
	echo 'DROP TABLE IF EXISTS automated_test_results;CREATE TABLE automated_test_results(ID SERIAL PRIMARY KEY, FEATURE TEXT, TEST_NAME TEXT, RESULT boolean);' | (sudo -u $(DBUSER)  psql)

post-tests-script:
	cd $(CURRENT_DIR)/tests/csharp/DotNetTestProject/ && rm -rf bin obj
	cd $(CURRENT_DIR)/
	echo 'SELECT FEATURE, TEST_NAME, RESULT from automated_test_results;' | (sudo -u $(DBUSER)  psql 2>&1) | tee automated_test_results/automated_test_results.out
	echo 'SELECT RESULT, COUNT(1) FROM automated_test_results GROUP BY RESULT;' | (sudo -u $(DBUSER)  psql)


# xUnit test directory
XUNIT_TEST_DIR := $(CURRENT_DIR)/tests/xUnit
# Command to run xUnit tests
RUN_XUNIT_TESTS = cd $(XUNIT_TEST_DIR) && dotnet test

pldotnet-tests:
	$(MAKE) pre-tests-script
	$(RUN_XUNIT_TESTS)

csharp-tests:
	$(MAKE) pre-tests-script
	$(RUN_XUNIT_TESTS) --filter Language=CSharp

csharp-tests-cats:
	for sqlfile in tests/csharp/*.sql; do \
		echo "Running $$sqlfile"; \
		cat $$sqlfile | (sudo -u postgres psql 2>&1) | tee automated_test_results/`basename $$sqlfile .sql`.out; \
	done

pldotnet-tests-sql:
	$(MAKE) pre-tests-script
	$(MAKE) csharp-tests-cats
	$(MAKE) post-tests-script

csharp-tests-sql:
	$(MAKE) pre-tests-script
	$(MAKE) csharp-tests-cats
	$(MAKE) post-tests-script

stress-test:
	mkdir -p automated_test_results
	find automated_test_results -mindepth 1 -delete
	echo 'DROP TABLE automated_test_results;CREATE TABLE automated_test_results(ID SERIAL PRIMARY KEY, FEATURE TEXT, TEST_NAME TEXT, RESULT boolean);' | (sudo -u $(DBUSER) psql)
	sudo bash tests/stress_test/stress_test.sh

benchmark-tests:
	mkdir -p automated_test_results
	cat tests/benchmark/python/init-extension.sql | (sudo -u $(DBUSER) psql)
	echo "ALTER DATABASE postgres SET pljava.libjvm_location TO '$$(sudo find /usr -name libjvm.so | head -n 1)';" | sudo -u $(DBUSER) psql
	cat tests/benchmark/java/init-extension.sql | (sudo -u $(DBUSER) psql)
	cat tests/benchmark/perl/init-extension.sql | (sudo -u $(DBUSER) psql)
	cat tests/benchmark/lua/init-extension.sql | (sudo -u $(DBUSER) psql)
	cat tests/benchmark/tcl/init-extension.sql | (sudo -u $(DBUSER) psql)
	cat tests/benchmark/r/init-extension.sql | (sudo -u $(DBUSER) psql)
	cat tests/benchmark/v8javascript/init-extension.sql | (sudo -u $(DBUSER) psql)
	cd $(CURRENT_DIR)/tests/benchmark/java/test-suite && mvn install && cd $(CURRENT_DIR)/
	echo "select sqlj.install_jar('file:$(CURRENT_DIR)/tests/benchmark/java/test-suite/target/test-suite-1.0.0.jar', 'testsuite', true);" | (sudo -u $(DBUSER) psql)
	echo "select sqlj.set_classpath('public', 'testsuite');" | (sudo -u $(DBUSER) psql)
	bash tests/benchmark/benchmark.sh

spi-tests:
	$(MAKE) pre-tests-script
	cat tests/csharp/testspi.sql | (sudo -u postgres  psql 2>&1) | tee automated_test_results/testspi.out
	$(MAKE) post-tests-script
