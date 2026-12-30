# RV Tube pour Windows

Lecteur YouTube portable pour Windows : recherche, lecture sans publicité, téléchargement en MP4 (jusqu'à 4K) ou en audio (M4A / MP3).

- Lecture : moteur VLC (LibVLCSharp) ; flux récupérés avec [YoutubeExplode](https://github.com/Tyrrrz/YoutubeExplode).
- Fenêtre flottante : la vidéo se détache de RV Tube et peut rester toujours au-dessus des autres fenêtres (bouton épingle).
- Sous-titres comme sur YouTube (bouton CC ou touche C) : ceux de la vidéo, ou la traduction automatique en français.
- Téléchargement : image et son récupérés par morceaux, puis assemblés par ffmpeg. Les fichiers vont dans `Téléchargements\RV Tube`.
- Mise à jour : un robot GitHub Actions vérifie chaque jour si YoutubeExplode a une nouvelle version. Si oui, il recompile et publie un nouveau `RVTube.exe`. L'application le propose une fois par jour, ou à la demande avec le bouton « Mise à jour ».

Le dossier de l'application contient `RVTube.exe`, `ffmpeg.exe` et `libvlc\` (ces deux derniers ne sont pas dans ce dépôt). Il faut le runtime .NET 10 Desktop.
