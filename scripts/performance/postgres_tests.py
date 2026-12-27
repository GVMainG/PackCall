"""Run all .NET tests in Docker against a fresh, migrated PostgreSQL database."""

import argparse
import subprocess
import sys
import time
import uuid
from pathlib import Path

from collectors import CollectionError, command
from session import REPO, atomic


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, help="new directory for test results")
    args = parser.parse_args()
    sid = str(uuid.uuid4())
    network = "packcall-perf-tests-" + sid
    database = network + "-db"
    sdk = network + "-sdk"
    output = args.output.resolve() if args.output else REPO / "artifacts/performance" / sid
    output.mkdir(parents=True)
    connection = f"Host={database};Database=postgres;Username=postgres;Pooling=false"
    exit_code = 1
    command(["docker", "network", "create", network])
    try:
        command([
            "docker", "run", "-d", "--name", database, "--network", network,
            "-e", "POSTGRES_HOST_AUTH_METHOD=trust", "postgres:18.6-alpine3.24",
        ])
        for _ in range(60):
            try:
                command(["docker", "exec", database, "pg_isready", "-h", "127.0.0.1", "-U", "postgres"])
                break
            except CollectionError:
                time.sleep(0.5)
        else:
            raise RuntimeError("Test PostgreSQL did not become ready")

        result = subprocess.run([
            "docker", "run", "--rm", "--name", sdk, "--network", network, "-w", "/work",
            "-e", f"PACKCALL_TEST_POSTGRES={connection}",
            "-e", f"ConnectionStrings__Postgres={connection}",
            "-e", "PACKCALL_ENVIRONMENT=test", "-e", "TEST_SENDER_MODE=inprocess",
            "--mount", f"type=bind,source={REPO},target=/source,readonly",
            "--mount", f"type=bind,source={output},target=/results",
            "mcr.microsoft.com/dotnet/sdk:10.0", "sh", "-ec",
            "tar -C /source --exclude=bin --exclude=obj -cf /tmp/source.tar config src tests; "
            "tar -xf /tmp/source.tar; "
            "dotnet run --project src/PackCall.Migrator; "
            "dotnet test tests/PackCall.Test --logger 'trx;LogFileName=full.trx' --results-directory /results",
        ], timeout=600)
        exit_code = result.returncode
        if not exit_code:
            exit_code = subprocess.run([
                sys.executable, REPO / "scripts/ci/check_trx.py", "--forbid-skipped", output / "full.trx",
            ]).returncode
        return exit_code
    finally:
        atomic(output / "test-result.json", {"exit_code": exit_code, "isolated": True})
        print(output, flush=True)
        for container in (sdk, database):
            subprocess.run(["docker", "rm", "-f", "-v", container], capture_output=True, timeout=30)
        command(["docker", "network", "rm", network])


if __name__ == "__main__":
    sys.exit(main())
