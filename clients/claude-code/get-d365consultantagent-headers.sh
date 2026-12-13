#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# Emet l'en-tete Authorization du connecteur D365ConsultantAgent, pour Claude Code.
# Equivalent macOS / Linux de get-d365agent-headers.cmd — voir ce fichier et le
# README pour le pourquoi (Entra ID ne sait pas enregistrer un client OAuth
# dynamiquement, ce que Claude Code exige).
#
# Rendre executable apres copie : chmod +x get-d365agent-headers.sh
# ---------------------------------------------------------------------------
set -u

# Identifiant de l'application API D365ConsultantAgent de votre ESN.
# Ou le trouver : console D365ConsultantAgent, onglet Acces de l'environnement.
RESOURCE="api://REMPLACER-clientId-de-l-api-D365ConsultantAgent"

TOKEN=$(az account get-access-token --resource "$RESOURCE" --query accessToken -o tsv 2>/dev/null)

# Pas de session az : objet vide plutot qu'une erreur, pour que le serveur
# reponde un 401 franc — un diagnostic lisible, la ou un script en echec ne
# dirait rien du tout.
if [ -z "$TOKEN" ]; then
  echo '{}'
  exit 0
fi

printf '{"Authorization": "Bearer %s"}\n' "$TOKEN"
