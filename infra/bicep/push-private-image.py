"""Push a local Docker image to a private registry through Bastion."""

import argparse
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.parse

SSH_PORT = 50222
SOCKS_PORT = 49296


def wait_for_port(process, port, log, timeout=90):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if process.poll() is not None:
            log.flush()
            log.seek(0)
            raise RuntimeError(f"Tunnel exited: {log.read().strip()}")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=1):
                return
        except OSError:
            time.sleep(1)
    raise TimeoutError(f"Tunnel did not open localhost:{port} within {timeout}s")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", required=True, help="Local Docker image")
    parser.add_argument("--target", required=True, help="Full private ACR image:tag")
    parser.add_argument("--registry", required=True, help="Registry hostname")
    parser.add_argument("--subscription", required=True, help="Azure subscription ID")
    parser.add_argument("--tenant", required=True, help="Entra tenant ID")
    parser.add_argument("--resource-group", required=True, help="Azure resource group")
    parser.add_argument("--bastion-name", required=True, help="Azure Bastion name")
    parser.add_argument("--vm-name", required=True, help="Jump VM name")
    parser.add_argument(
        "--crane", default=str(Path.home() / ".obo-private-tools" / "crane.exe")
    )
    args = parser.parse_args()
    if not args.target.startswith(args.registry + "/") or "@" in args.target:
        parser.error(f"Target must be a tagged image in {args.registry}")
    if ":" not in args.target.rsplit("/", 1)[-1]:
        parser.error("Target must include an explicit tag")
    key = Path.home() / ".ssh" / "obo-registry-tunnel-ed25519"
    known_hosts = Path.home() / ".ssh" / "obo-jump-known-hosts"
    az_cmd = shutil.which("az.cmd")
    if not az_cmd:
        raise RuntimeError("Azure CLI was not found on PATH")
    az_python = Path(az_cmd).resolve().parent.parent / "python.exe"
    for path in (key, known_hosts, Path(args.crane), az_python):
        if not path.is_file():
            raise FileNotFoundError(f"Required file not found: {path}")
    for port in (SSH_PORT, SOCKS_PORT):
        with socket.socket() as sock:
            try:
                sock.bind(("127.0.0.1", port))
            except OSError as exc:
                raise RuntimeError(f"Local port {port} is unavailable") from exc

    az = [str(az_python), "-IBm", "azure.cli"]
    vm_resource_id = (
        f"/subscriptions/{args.subscription}/resourceGroups/{args.resource_group}"
        f"/providers/Microsoft.Compute/virtualMachines/{args.vm_name}"
    )
    processes = []
    with tempfile.TemporaryDirectory(prefix="obo-private-push-") as directory:
        env = os.environ.copy()
        env["AZ_INSTALLER"] = "MSI"
        try:
            with open(Path(directory) / "bastion.log", "w+", encoding="utf-8") as bastion_log:
                bastion = subprocess.Popen(
                    az + ["network", "bastion", "tunnel", "--subscription", args.subscription,
                          "--name", args.bastion_name, "--resource-group", args.resource_group,
                          "--target-resource-id", vm_resource_id, "--resource-port", "22",
                          "--port", str(SSH_PORT)],
                    stdout=bastion_log, stderr=subprocess.STDOUT, env=env,
                )
                processes.append(bastion)
                wait_for_port(bastion, SSH_PORT, bastion_log)
                with open(Path(directory) / "ssh.log", "w+", encoding="utf-8") as ssh_log:
                    ssh = subprocess.Popen(
                        ["ssh", "-N", "-D", f"127.0.0.1:{SOCKS_PORT}",
                         "-p", str(SSH_PORT), "-i", str(key),
                         "-o", "BatchMode=yes", "-o", "IdentitiesOnly=yes",
                         "-o", "ExitOnForwardFailure=yes", "-o", "StrictHostKeyChecking=yes",
                         "-o", f"UserKnownHostsFile={known_hosts}",
                         "obo-registry-tunnel@127.0.0.1"],
                        stdout=ssh_log, stderr=subprocess.STDOUT,
                    )
                    processes.append(ssh)
                    wait_for_port(ssh, SOCKS_PORT, ssh_log)
                    token = subprocess.run(
                        az + ["account", "get-access-token", "--subscription", args.subscription,
                              "--resource", "https://management.azure.com/",
                              "--query", "accessToken", "-o", "tsv"],
                        check=True, capture_output=True, text=True, env=env,
                    ).stdout.strip()
                    body = urllib.parse.urlencode({
                        "grant_type": "access_token", "service": args.registry,
                        "tenant": args.tenant, "access_token": token,
                    })
                    exchange = subprocess.run(
                        ["curl.exe", "--silent", "--show-error", "--fail",
                         "--connect-timeout", "20", "--proxy",
                         f"socks5h://127.0.0.1:{SOCKS_PORT}", "--data-binary", "@-",
                         f"https://{args.registry}/oauth2/exchange"],
                        input=body, capture_output=True, text=True, check=True,
                    )
                    refresh = json.loads(exchange.stdout)["refresh_token"]
                    env["DOCKER_CONFIG"] = directory
                    env["HTTPS_PROXY"] = f"socks5://127.0.0.1:{SOCKS_PORT}"
                    env["HTTP_PROXY"] = env["HTTPS_PROXY"]
                    env["https_proxy"] = env["HTTPS_PROXY"]
                    env["http_proxy"] = env["HTTPS_PROXY"]
                    env.pop("NO_PROXY", None)
                    env.pop("no_proxy", None)
                    env.pop("ALL_PROXY", None)
                    env.pop("all_proxy", None)
                    subprocess.run(
                        [args.crane, "auth", "login", args.registry, "--username",
                         "00000000-0000-0000-0000-000000000000", "--password-stdin"],
                        input=refresh, text=True, check=True, env=env,
                    )
                    tar = str(Path(directory) / "image.tar")
                    subprocess.run(["docker", "save", "-o", tar, args.source], check=True)
                    pushed = subprocess.run(
                        [args.crane, "push", tar, args.target],
                        check=True, env=env, capture_output=True, text=True,
                    ).stdout.strip()
                    digest = subprocess.run(
                        [args.crane, "digest", args.target],
                        check=True, env=env, capture_output=True, text=True,
                    ).stdout.strip()
                    if "@" not in pushed or pushed.rsplit("@", 1)[-1] != digest:
                        raise RuntimeError(f"Push and registry digests differ: {pushed}, {digest}")
                    print(f"Verified {args.target}: {digest}")
        finally:
            for process in reversed(processes):
                if process.poll() is None:
                    process.terminate()
                    process.wait(timeout=15)


if __name__ == "__main__":
    try:
        main()
    except subprocess.CalledProcessError as exc:
        print(f"Command failed with exit code {exc.returncode}.", file=sys.stderr)
        if exc.stderr:
            print(exc.stderr.strip(), file=sys.stderr)
        sys.exit(exc.returncode or 1)
