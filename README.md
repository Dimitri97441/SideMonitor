# SideMonitor

Barre latérale de surveillance système pour Windows 10/11 : légère, en français, et **sans pilote noyau**.

Elle a été créée comme alternative sûre aux outils qui chargent le pilote vulnérable *WinRing0*
(signalé par Microsoft Defender comme `VulnerableDriver:WinNT/Winring0`).

## Ce qu'elle affiche

| Section | Informations |
|---|---|
| Horloge | Heure, date, durée depuis le dernier démarrage (rappel au-delà de 7 jours) |
| Processeur | Charge totale, fréquence réelle, charge de chaque cœur |
| Mémoire | Mémoire vive et mémoire virtuelle |
| Carte graphique (NVIDIA, AMD, Intel) | Charge, température, mémoire vidéo, fréquence, consommation (NVIDIA et AMD) |
| Batterie | Niveau de charge, secteur / batterie |
| Disques | Espace libre, vitesse de lecture / écriture |
| Réseau | Débit descendant / montant, adresse IP |

## Fonctionnement

- Ancrée au bord gauche ou droit de l'écran ; elle **réserve son espace**, les fenêtres agrandies ne passent pas dessous.
- **Fond transparent** par défaut : seuls le texte et les jauges s'affichent sur le fond d'écran,
  avec une ombre douce pour rester lisibles. L'opacité du fond se règle de 0 à 100 % (clic droit → Opacité du fond).
- Passe automatiquement derrière les applications en plein écran (jeux).
- **Clic droit** sur la barre ou sur l'icône de notification : côté, largeur, opacité, premier plan,
  réservation de l'espace, surveillance de la carte graphique, démarrage avec Windows, quitter.
- **Clic gauche** sur l'icône de notification : afficher / masquer.
- Environ 70 Mo de mémoire, charge processeur négligeable.

### D'où viennent les mesures (aucun pilote installé)

- Processeur : `NtQuerySystemInformation` (par cœur) et compteurs de performance WMI (fréquence).
- Mémoire : `GlobalMemoryStatusEx`.
- Disques : `DriveInfo` et compteurs WMI `Win32_PerfFormattedData_PerfDisk_LogicalDisk`.
- Réseau : `System.Net.NetworkInformation`.
- Carte graphique NVIDIA : `nvidia-smi`, fourni avec le pilote NVIDIA.
- Autres cartes (AMD Radeon, Intel) : interfaces de Windows, comme le Gestionnaire des tâches (DXGI, compteurs « GPU Engine » et « GPU Adapter Memory », D3DKMT pour la température et la fréquence).
- Cartes AMD, en complément : AMD Display Library (`atiadlxx.dll`, installée avec le pilote AMD) pour la température et la consommation quand Windows ne les donne pas.
- Clic droit → « Diagnostic carte graphique » écrit un rapport `SideMonitor-diagnostic.txt` sur le Bureau.

La température du processeur n'est volontairement **pas** affichée : Windows ne l'expose qu'à travers
un pilote noyau, exactement ce que ce projet évite.

## Installer

Le plus simple : téléchargez **`SideMonitor-Setup.exe`** depuis la page
[Releases](https://github.com/Dimitri97441/SideMonitor/releases/latest), lancez-le et cliquez sur **Installer**.

Le programme n'est pas signé numériquement : Windows SmartScreen peut afficher « Windows a protégé votre
ordinateur ». Cliquez alors sur **Informations complémentaires**, puis **Exécuter quand même**.

Installation silencieuse : `SideMonitor-Setup.exe /S`.

## Compiler et installer depuis le code

Aucun SDK n'est nécessaire : le compilateur C# fourni avec Windows (.NET Framework 4.x) suffit.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1     # crée bin\SideMonitor.exe et bin\SideMonitor-Setup.exe
powershell -ExecutionPolicy Bypass -File .\install.ps1   # installe pour l'utilisateur courant
```

L'installation (sans droits administrateur) :

- copie le programme dans `%LOCALAPPDATA%\Programs\SideMonitor` ;
- ajoute un raccourci au menu Démarrer et le démarrage avec Windows ;
- l'enregistre dans *Paramètres → Applications installées* pour pouvoir le désinstaller.

Les réglages sont enregistrés dans `%APPDATA%\SideMonitor\reglages.ini`.

> Sur un portable à double carte graphique, interroger la carte NVIDIA peut l'empêcher de se mettre
> en veille. Décochez « Surveiller la carte graphique » si l'autonomie sur batterie baisse.

## Licence

MIT, voir [LICENSE](LICENSE).
