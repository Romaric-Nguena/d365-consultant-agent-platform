# Empaquette le runner D365ConsultantAgent en **exécutable autonome mono-fichier** (proposition #38).
#
# Pourquoi : aujourd'hui le mode local se lance par `dotnet run --project src/D365ConsultantAgent.Mcp`, ce qui
# suppose que le consultant dispose du **code source de D365ConsultantAgent**. Acceptable pour l'éditeur,
# impossible pour le consultant d'une ESN cliente.
#
# Ce que ce script fait — et ne fait pas :
#   ✔ un binaire unique, sans SDK .NET requis pour l'EXÉCUTER (runtime embarqué) ;
#   ✔ ReadyToRun : démarrage plus rapide, et l'IL n'est plus lisible tel quel ;
#   ✘ pas d'obfuscateur, pas d'installeur, pas de licence — voir la note en fin de fichier.
#
# ⚠️ Le SDK .NET reste nécessaire sur le poste pour **compiler les plugins du client** : le runner
#    orchestre `dotnet build`, il ne le remplace pas. `get_server_info` le dit explicitement.
#
# Usage : powershell -File scripts/publish-runner.ps1 [-Runtime win-x64] [-Output .publish/runner]
#
# Windows PowerShell 5.1 suffit. La ligne annonçait `pwsh` (PowerShell 7), absent des postes —
# même piège que dans deploy-azure.ps1, corrigé le 30/07/2026.

[CmdletBinding()]
param(
    [string]$Runtime = 'win-x64',
    [string]$Output = '.publish/runner'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$target = Join-Path $repo $Output

Write-Host "==> Publication du runner ($Runtime)" -ForegroundColor Cyan
dotnet publish (Join-Path $repo 'src/D365ConsultantAgent.Mcp') `
    -c Release `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:PublishReadyToRun=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $target `
    --nologo
if ($LASTEXITCODE -ne 0) { throw "La publication a échoué (code $LASTEXITCODE)." }

# Le guide du consultant voyage AVEC le binaire : un exécutable seul, sans mode d'emploi, produit
# exactement les blocages que ce lot cherche à supprimer.
Copy-Item (Join-Path $repo 'clients/runner/README.md') (Join-Path $target 'README.md') -Force

# Les gabarits AUSSI, et pour la même raison — mais elle est plus dure : sans eux le binaire démarre,
# annonce ses tools, et ne refuse qu'AU MOMENT du scaffold, sur un chemin qui n'existe pas. Constaté
# le 21/08/2026 en pleine livraison du ticket 209 : `scaffold_webresource` a rendu « Template
# 'Form.js.template' not found », et `scaffold_plugin` lit la même clé de configuration, donc les
# deux étaient morts. Un exécutable publié seul est incomplet, pas seulement mal documenté.
$templates = Join-Path $repo 'templates'
if (-not (Test-Path $templates)) { throw "Les gabarits sont introuvables ($templates) : le runner serait publié incomplet." }
Copy-Item $templates (Join-Path $target 'templates') -Recurse -Force

$exe = Get-ChildItem $target -Filter 'D365ConsultantAgent.Mcp*' |
    Where-Object { $_.Extension -in '.exe', '' } |
    Select-Object -First 1

Write-Host "==> Publié" -ForegroundColor Cyan
Write-Host ("    {0} ({1:N1} Mo)" -f $exe.Name, ($exe.Length / 1MB))
Write-Host "    $target"
Write-Host ""
Write-Host "Vérification rapide : lancez l'exécutable puis appelez get_server_info —" -ForegroundColor Yellow
Write-Host "il liste ce que le poste sait faire et ce qu'il manque." -ForegroundColor Yellow

# --- Protection de l'IP : ce qui reste à faire, et pourquoi ce n'est pas ici -------------------
# ADR/proposition #28 retient trois couches : (1) binaire, (2) runner mince — la gouvernance, les
# templates et les prompts restent hébergés, (3) licence liée à l'identité (jeton Entra, révocable).
# Seule (1) est couverte par ce script, et partiellement : l'IL d'un mono-fichier reste
# décompilable. (3) suppose un service de licence côté serveur — le construire sans aucun
# consultant tiers réel serait de la complexité prématurée, au même titre que l'option B d'ADR-015
# écartée le 27/07. À reprendre quand une ESN tierce aura de vrais consultants.
