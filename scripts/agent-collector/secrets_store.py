from __future__ import annotations

import ctypes
import platform
import subprocess
from typing import Protocol


class SecretNotFoundError(RuntimeError):
    """Raised when a required secret cannot be read from the OS secrets store."""


class SecretStore(Protocol):
    def get_secret(self, service: str, account: str) -> str:
        ...


class SecretRedactor:
    """Scrubs registered secret values from logs, error messages, and alerts."""

    def __init__(self) -> None:
        self._secrets: list[str] = []

    def register(self, value: str | None) -> None:
        if value and len(value.strip()) >= 6:
            cleaned = value.strip()
            if cleaned not in self._secrets:
                self._secrets.append(cleaned)

    def redact(self, text: str) -> str:
        result = text
        for secret in self._secrets:
            if secret in result:
                result = result.replace(secret, "[REDACTED]")
        return result


class OsSecretStore:
    """
    Reads secrets strictly from the local OS secrets store:
      - optional python 'keyring' library if installed
      - macOS Keychain via 'security find-generic-password'
      - Linux Secret Service via 'secret-tool lookup'
      - Windows Credential Manager via Win32 CredReadW (ctypes)
    Secrets are never read from code, repo files, or CLI arguments.
    """

    def get_secret(self, service: str, account: str) -> str:
        try:
            import keyring  # type: ignore[import-not-found]

            value = keyring.get_password(service, account)
            if value:
                return value.strip()
        except Exception:
            pass

        system = platform.system()
        if system == "Darwin":
            return self._read_macos_keychain(service, account)
        if system == "Linux":
            return self._read_linux_secret_service(service, account)
        if system == "Windows":
            return self._read_windows_credential_manager(service, account)

        raise SecretNotFoundError(
            f"Unsupported OS '{system}' for built-in secrets store lookup "
            f"(service='{service}', account='{account}'). Install the Python 'keyring' package."
        )

    @staticmethod
    def _read_macos_keychain(service: str, account: str) -> str:
        proc = subprocess.run(
            ["security", "find-generic-password", "-s", service, "-a", account, "-w"],
            capture_output=True,
            text=True,
            check=False,
        )
        if proc.returncode != 0 or not proc.stdout.strip():
            raise SecretNotFoundError(
                f"Secret not found in macOS Keychain for service='{service}', account='{account}'."
            )
        return proc.stdout.strip()

    @staticmethod
    def _read_linux_secret_service(service: str, account: str) -> str:
        proc = subprocess.run(
            ["secret-tool", "lookup", "service", service, "account", account],
            capture_output=True,
            text=True,
            check=False,
        )
        if proc.returncode != 0 or not proc.stdout.strip():
            raise SecretNotFoundError(
                f"Secret not found in Linux Secret Service for service='{service}', account='{account}'."
            )
        return proc.stdout.strip()

    @staticmethod
    def _read_windows_credential_manager(service: str, account: str) -> str:
        target = f"{service}:{account}"
        advapi32 = ctypes.windll.advapi32  # type: ignore[attr-defined]

        class CREDENTIALW(ctypes.Structure):
            _fields_ = [
                ("Flags", ctypes.c_uint32),
                ("Type", ctypes.c_uint32),
                ("TargetName", ctypes.c_wchar_p),
                ("Comment", ctypes.c_wchar_p),
                ("LastWritten", ctypes.c_uint64),
                ("CredentialBlobSize", ctypes.c_uint32),
                ("CredentialBlob", ctypes.POINTER(ctypes.c_char)),
                ("Persist", ctypes.c_uint32),
                ("AttributeCount", ctypes.c_uint32),
                ("Attributes", ctypes.c_void_p),
                ("TargetAlias", ctypes.c_wchar_p),
                ("UserName", ctypes.c_wchar_p),
            ]

        pcred = ctypes.POINTER(CREDENTIALW)()
        ok = advapi32.CredReadW(ctypes.c_wchar_p(target), 1, 0, ctypes.byref(pcred))
        if not ok:
            raise SecretNotFoundError(
                f"Secret not found in Windows Credential Manager for target='{target}'."
            )
        try:
            blob_size = pcred.contents.CredentialBlobSize
            raw = ctypes.string_at(pcred.contents.CredentialBlob, blob_size)
            try:
                value = raw.decode("utf-16-le").strip()
            except UnicodeDecodeError:
                value = raw.decode("utf-8").strip()
            if not value:
                raise SecretNotFoundError(f"Empty credential stored for target='{target}'.")
            return value
        finally:
            advapi32.CredFree(pcred)
