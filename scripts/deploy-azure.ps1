# Déploiement applicatif D365ConsultantAgent sur Azure App Service (Linux).
#
# Ce script existe pour verrouiller trois pièges rencontrés le 19/07/2026 :
#  1. le zip DOIT avoir des séparateurs POSIX — Compress-Archive et
#     ZipFile.CreateFromDirectory écrivent des antislashs, et App Service Linux aplatit alors
#     tous les sous-dossiers (wwwroot, runtimes, ressources localisées) ;
#  2. WEBSITE_RUN_FROM_PACKAGE='1' est réservé à Windows — sur Linux les déploiements
#     partaient dans /home/data/SitePackages sans jamais atteindre l'application (cf. Bicep) ;
#  3. l'application doit être redémarrée après un déploiement `--clean`, sinon elle démarre
#     pendant la synchronisation des fichiers et ne voit pas encore son wwwroot.
#
# L'infrastructure elle-même se déploie séparément : az deployment group create -f infra/azure/main.bicep
#
# Usage : powershell -File scripts/deploy-azure.ps1 [-ResourceGroup d365agent-dev] [-ApiApp ...] [-McpApp ...]
#
# Windows PowerShell 5.1 suffit et c'est ce qui est installé par défaut. La ligne d'usage
# annonçait `pwsh` (PowerShell 7), absent des postes : suivre la documentation à la lettre
# renvoyait un « command not found » sans indice. Constaté le 30/07/2026 en déployant.
# Les accents de la sortie sont mutilés en 5.1 — cosmétique, le déploiement est correct.

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ResourceGroup,
    [Parameter(Mandatory = $true)][string]$ApiApp,
    [Parameter(Mandatory = $true)][string]$McpApp
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $repo '.publish'

function Invoke-Step($Message, [scriptblock]$Action) {
    Write-Host "==> $Message" -ForegroundColor Cyan
    # Out-Host et non le flux de sortie : sinon la sortie des commandes se mélangerait à la
    # valeur de retour des fonctions appelantes (Publish-App renvoie un chemin).
    & $Action | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$Message a échoué (code $LASTEXITCODE)." }
}

function Publish-App($Project, $OutputName) {
    $out = Join-Path $publish $OutputName
    Invoke-Step "dotnet publish $Project" { dotnet publish (Join-Path $repo $Project) -c Release -o $out --nologo }
    return $out
}

function Deploy-App($AppName, $Folder) {
    $zip = Join-Path $publish "$AppName.zip"
    Invoke-Step "Empaquetage $AppName (séparateurs POSIX)" {
        python (Join-Path $PSScriptRoot 'make-zip.py') $Folder $zip
    }
    Invoke-Step "Déploiement $AppName" {
        az webapp deploy -g $ResourceGroup -n $AppName --src-path $zip --type zip `
            --clean true --restart true --track-status false --query status -o tsv
    }
    Invoke-Step "Redémarrage $AppName" { az webapp restart -g $ResourceGroup -n $AppName -o none }
}

# --- API d'administration + console embarquée -------------------------------------------
$apiOut = Publish-App 'src/D365ConsultantAgent.AdminApi' 'api'

Invoke-Step 'Build de la console' {
    Push-Location (Join-Path $repo 'console')
    try { npm run build } finally { Pop-Location }
}

$wwwroot = Join-Path $apiOut 'wwwroot'
New-Item -ItemType Directory -Force -Path $wwwroot | Out-Null
Copy-Item -Recurse -Force (Join-Path $repo 'console/dist/*') $wwwroot
# Page d'entrée publique (seule ressource anonyme avec /healthz) : elle amorce la connexion
# Entra, la plateforme répondant sinon 401 sans page de connexion.
Copy-Item -Force (Join-Path $repo 'console/public-start.html') (Join-Path $wwwroot 'start.html')

Deploy-App $ApiApp $apiOut

# --- Serveur MCP ------------------------------------------------------------------------
Deploy-App $McpApp (Publish-App 'src/D365ConsultantAgent.Mcp' 'mcp')

# --- Vérification -----------------------------------------------------------------------
Write-Host '==> Vérification' -ForegroundColor Cyan
foreach ($app in @($ApiApp, $McpApp)) {
    # Démarrage à froid : on réessaie plutôt que d'échouer sur la première seconde.
    $status = 'injoignable'
    foreach ($attempt in 1..10) {
        try {
            $status = (Invoke-WebRequest -Uri "https://$app.azurewebsites.net/healthz" -TimeoutSec 120 -UseBasicParsing).Content
            break
        }
        catch {
            $status = "HTTP $([int]$_.Exception.Response.StatusCode)"
            Start-Sleep -Seconds 30
        }
    }
    Write-Host "    $app : $status"
}
Write-Host "    Console : https://$ApiApp.azurewebsites.net/start.html" -ForegroundColor Green
