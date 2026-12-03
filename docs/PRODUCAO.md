# GED Dinâmico com acesso restrito

A implantação usa um único endereço HTTPS para React e API. O Nginx atende
apenas em loopback no host. Configure no Cloudflare Tunnel o hostname
HTTPS escolhido para encaminhar a `http://127.0.0.1:8087`. Se a porta estiver
ocupada, ajuste `GED_WEB_PORT` e use a mesma porta no túnel. PostgreSQL e API
são acessíveis na rede interna do Compose.

## Contas

No servidor Windows, crie um arquivo privado fora do repositório. A
configuração tem este formato. Substitua todos os valores de exemplo.

```json
{
  "Auth": {
    "Accounts": [
      {
        "Username": "operador",
        "TenantId": "11111111-1111-4111-8111-111111111111",
        "PasswordHash": "<hash ASP.NET Identity>"
      }
    ]
  }
}
```

Use um UUID por empresa. Use o UUID de demonstração acima apenas se a
conta tiver de acessar dados existentes desse tenant. Contas da mesma
empresa compartilham seus documentos, modelos, lotes e arquivo físico.
Para revogar uma conta ou trocar a senha, altere o arquivo e reinicie a API.
As sessões anteriores da conta alterada deixam de ser aceitas.

Gere o hash com o executável da API. O comando lê a senha por stdin. No
PowerShell, leia a senha sem exibir os caracteres:

```powershell
$gedPassword = Read-Host "Senha da conta GED" -AsSecureString
$gedClear = [System.Net.NetworkCredential]::new("", $gedPassword).Password
try {
    $gedClear | dotnet run --project backend/Ged.Api/Ged.Api.csproj --no-launch-profile -- --hash-password
} finally {
    Remove-Variable gedClear, gedPassword
}
```

Configure `GED_ACCOUNTS_FILE` com o caminho absoluto do arquivo no servidor
e `GED_DB_PASSWORD` com uma senha exclusiva para este banco. Use um
arquivo de ambiente privado ou o ambiente do processo. O cookie de sessão
exige HTTPS no navegador e é protegido por chaves persistidas em volume.

## Inicialização

Em `C:\git\GED-Dinamico`, com Docker Desktop iniciado:

```powershell
docker compose -p ged-production -f docker-compose.production.yml up -d --build
docker compose -p ged-production -f docker-compose.production.yml ps
Invoke-RestMethod http://127.0.0.1:8087/api/health
```

Esse projeto Compose inicia volumes próprios. Para dados existentes,
planeje backup e restauração conjunta do banco e dos arquivos, com teste
de recuperação antes de apontar o túnel. Proteja também o volume das
chaves da sessão e mantenha cópias do arquivo de contas em local restrito.

Valide no hostname HTTPS o login, a inclusão e a leitura de um PDF de teste,
a saída da sessão e o isolamento entre duas empresas de teste. O modo de
demonstração, o Swagger e a importação de pasta ficam desativados nessa
implantação.
