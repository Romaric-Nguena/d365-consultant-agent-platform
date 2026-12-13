@echo off
REM ---------------------------------------------------------------------------
REM Emet l'en-tete Authorization du connecteur D365ConsultantAgent, pour Claude Code.
REM
REM Pourquoi ce script existe : Claude Code enregistre son client OAuth
REM DYNAMIQUEMENT (RFC 7591). Entra ID ne le permet pas — il exige une
REM application declaree a l'avance. Sans ce contournement, /mcp echoue sur
REM « Incompatible auth server: does not support dynamic client registration ».
REM
REM Claude Code lance ce script a chaque connexion, et le RELANCE sur un 401 ou
REM un 403 avant de retenter l'appel une fois. L'expiration du jeton se repare
REM donc toute seule, et aucun secret n'est ecrit nulle part : le jeton est
REM demande a la session `az login` puis emis une fois, sur la sortie standard.
REM
REM Sortie attendue : un objet JSON de paires cle/valeur, et RIEN d'autre.
REM ---------------------------------------------------------------------------
setlocal

REM Identifiant de l'application API D365ConsultantAgent de votre ESN.
REM Ou le trouver : console D365ConsultantAgent, onglet Acces de l'environnement.
set "RESOURCE=api://REMPLACER-clientId-de-l-api-D365ConsultantAgent"

for /f "delims=" %%t in ('az account get-access-token --resource %RESOURCE% --query accessToken -o tsv 2^>nul') do set "TOKEN=%%t"

REM Pas de session az, ou pas d'acces a cette application : on rend un objet
REM vide plutot qu'une erreur. Claude Code tente alors la connexion sans
REM en-tete et le serveur repond un 401 franc — un diagnostic lisible, la ou
REM un script en echec ne dirait rien du tout.
if "%TOKEN%"=="" (
  echo {}
  exit /b 0
)

echo {"Authorization": "Bearer %TOKEN%"}
