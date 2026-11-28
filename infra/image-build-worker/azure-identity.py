#!/usr/bin/env python3
"""Refresh the worker's registry and TLS access configuration using the VM identity."""

import json
import os
from pathlib import Path
import re
import subprocess
import sys
from urllib.parse import urlencode, urlsplit
from urllib.request import Request, urlopen


def request(url, headers=None, data=None):
    with urlopen(Request(url, data=data, headers=headers or {}), timeout=20) as response:
        return json.load(response)


def token(audience):
    query = urlencode({"api-version": "2018-02-01", "resource": audience})
    return request("http://169.254.169.254/metadata/identity/oauth2/token?" + query,
                   {"Metadata": "true"})["access_token"]


def write_access_key(secret_url, output):
    secret = urlsplit(secret_url)
    if secret.scheme != "https" or not re.fullmatch(r"[\w-]+\.vault\.azure\.net", secret.netloc):
        raise ValueError("Expected an Azure Key Vault secret URL.")
    key = request(secret_url + "?api-version=7.4",
                  {"Authorization": "Bearer " + token("https://vault.azure.net")})["value"].strip()
    if not re.fullmatch(r"[a-f0-9]{64}", key):
        raise ValueError("Unexpected access key format.")
    path = Path(output)
    path.write_text("ImageBuildPilot__WorkerKey=" + key + "\n", encoding="utf-8")
    path.chmod(0o600)


def registry_login(registry, tenant, docker_config):
    if not re.fullmatch(r"[a-z0-9]+\.azurecr\.io", registry):
        raise ValueError("Expected an Azure Container Registry host.")
    exchange = urlencode({"grant_type": "access_token", "service": registry, "tenant": tenant,
                          "access_token": token("https://management.azure.com/")}).encode()
    password = request("https://" + registry + "/oauth2/exchange",
                       {"Content-Type": "application/x-www-form-urlencoded"}, exchange)["refresh_token"]
    subprocess.run(["docker", "--config", docker_config, "login", registry, "--username",
                    "00000000-0000-0000-0000-000000000000", "--password-stdin"], input=password,
                   text=True, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


if __name__ == "__main__":
    os.umask(0o077)
    try:
        operation, *arguments = sys.argv[1:]
        {"registry": registry_login, "key": write_access_key}[operation](*arguments)
    except Exception as error:
        details = " HTTP " + str(error.code) if hasattr(error, "code") else ""
        sys.exit(f"Image worker identity operation failed ({type(error).__name__}{details}).")
