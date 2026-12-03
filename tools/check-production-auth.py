"""Smoke-test production authentication against a disposable PostgreSQL database."""
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import sys
from tempfile import TemporaryDirectory
from time import sleep
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4


def main():
    runtime = os.environ.get("GED_DOTNET", "dotnet")
    dll = Path(sys.argv[1]).resolve()
    password = secrets.token_urlsafe(24)
    password_hash = subprocess.check_output(
        [runtime, str(dll), "--hash-password"], input=password + "\n", text=True
    ).strip()
    tenant_a, tenant_b = str(uuid4()), str(uuid4())
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    base_url = f"http://127.0.0.1:{port}"

    def call(path, expected, *, body=None, cookie=None, headers=None):
        headers = dict(headers or {})
        if isinstance(body, dict):
            headers["Content-Type"] = "application/json"
            body = json.dumps(body).encode()
        if cookie:
            headers["Cookie"] = cookie
        try:
            response = urlopen(Request(base_url + path, data=body, headers=headers), timeout=10)
        except HTTPError as error:
            response = error
        with response:
            data = response.read()
            assert response.status == expected, (path, response.status, expected, data)
            return response.headers, data

    with TemporaryDirectory(prefix="ged-auth-") as directory:
        env = dict(os.environ, ASPNETCORE_ENVIRONMENT="Production", ASPNETCORE_URLS=base_url,
                   ConnectionStrings__Default=os.environ["GED_AUTH_TEST_DATABASE"],
                   Storage__Root=directory, Auth__KeyDirectory=f"{directory}/keys", Auth__DemoEnabled="true")
        for index, (name, tenant) in enumerate((("empresa-a", tenant_a), ("empresa-b", tenant_b))):
            env.update({f"Auth__Accounts__{index}__Username": name, f"Auth__Accounts__{index}__TenantId": tenant,
                        f"Auth__Accounts__{index}__PasswordHash": password_hash})
        with open(Path(directory) / "api.log", "w+", encoding="utf-8") as logs:
            server = subprocess.Popen([runtime, str(dll)], env=env, cwd=dll.parent, stdout=logs, stderr=logs)
            try:
                for _ in range(80):
                    try:
                        call("/api/health", 200)
                        break
                    except URLError:
                        if server.poll() is not None:
                            raise
                        sleep(0.25)
                else:
                    raise RuntimeError("A API não ficou pronta.")

                spoofed = {"X-Tenant-Id": tenant_a}
                call("/api/documents", 401, headers=spoofed)
                _, session = call("/api/auth/session", 200)
                assert json.loads(session) == {"demo": False, "username": None}
                credentials = {"username": "empresa-a", "password": password}
                call("/api/auth/login", 403, body=credentials)
                write = {"X-Ged-Request": "1"}
                call("/api/auth/login", 401, body={**credentials, "password": "incorreta"}, headers=write)

                def login(name):
                    headers, _ = call("/api/auth/login", 200, body={**credentials, "username": name}, headers=write)
                    cookie = headers["Set-Cookie"]
                    assert all(flag in cookie.lower() for flag in ("secure", "httponly", "samesite=strict"))
                    return cookie.split(";", 1)[0]

                cookie_a = login("empresa-a")
                cookie_b = login("empresa-b")
                multipart = (b'--ged\r\nContent-Disposition: form-data; name="file"; filename="teste.txt"\r\n'
                             b'Content-Type: text/plain\r\n\r\nDocumento sintetico do GED\r\n--ged--\r\n')
                _, body = call("/api/documents/upload", 201, body=multipart, cookie=cookie_a,
                               headers={**write, "Content-Type": "multipart/form-data; boundary=ged"})
                document = "/api/documents/" + json.loads(body)["id"]
                call(document + "/file", 200, cookie=cookie_a, headers={"X-Tenant-Id": tenant_b})
                call(document, 404, cookie=cookie_b, headers=spoofed)
                call(document + "/file", 404, cookie=cookie_b, headers=spoofed)
                call(document + "/confirm", 404, body={"values": {}}, cookie=cookie_b, headers={**write, **spoofed})
                _, body = call("/api/documents", 200, cookie=cookie_b, headers=spoofed)
                assert json.loads(body) == []
                headers, _ = call("/api/auth/logout", 204, body=b"", cookie=cookie_a, headers=write)
                assert "expires=" in headers["Set-Cookie"].lower()
                print("Produção: login, cookies, saída, CSRF e isolamento dos documentos aprovados.")
            except Exception:
                logs.seek(0)
                print(logs.read(), file=sys.stderr)
                raise
            finally:
                server.terminate()
                server.wait(timeout=10)


if __name__ == "__main__":
    main()
