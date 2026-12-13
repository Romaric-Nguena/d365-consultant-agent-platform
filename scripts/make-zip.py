"""Construit un zip de déploiement App Service **Linux** à partir d'un dossier publish.

Pourquoi ce script plutôt que Compress-Archive / ZipFile.CreateFromDirectory : sous Windows,
ces deux-là écrivent les noms d'entrées avec des antislashs. App Service Linux ne les interprète
pas comme des séparateurs, si bien que tous les sous-dossiers (wwwroot, runtimes, ressources
localisées) arrivent aplatis en fichiers au nom bizarre — la console n'était jamais servie
(diagnostiqué le 19/07/2026). On force donc des séparateurs POSIX.

Usage : python scripts/make-zip.py <dossier_source> <zip_cible>
"""

import os
import sys
import zipfile


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__)
        return 2

    source, target = os.path.abspath(sys.argv[1]), os.path.abspath(sys.argv[2])
    if os.path.exists(target):
        os.remove(target)

    count = 0
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as archive:
        for directory, _, files in os.walk(source):
            for name in files:
                full = os.path.join(directory, name)
                arcname = os.path.relpath(full, source).replace(os.sep, "/")
                archive.write(full, arcname)
                count += 1

    print(f"{target} : {count} fichiers, {os.path.getsize(target)} octets")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
