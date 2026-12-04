; AI-Usage installer (Inno Setup).
; Built by build.bat, which passes /DAppVersion. The version lives in the csproj only.
;
; The scope question (for everyone or just me) is Inno's own elevation dialog, asked before the
; wizard itself runs (PrivilegesRequired/PrivilegesRequiredOverridesAllowed below). The folder
; page that follows carries the second choice: a checkbox switches to a portable copy - one
; single exe dropped into a folder the user picks, with nothing else written to this PC.
; Everything downstream reads IsPortableMode in [Code]. The foreground-activation plumbing below brings
; Setup to the front when a browser, Explorer or another app launched it. The in-app update downloads
; this setup and runs it silently.
;
; The app needs the .NET 10 Desktop Runtime and does not carry its own copy. When the runtime is
; missing, the [Code] section below downloads Microsoft's installer through RuntimeSetup.ps1 (which
; checks address, signature and signer before anything runs) and installs it before any file of the
; app is written, so a failed runtime step leaves nothing half installed. Standard and portable
; mode both need it, and so does a silent update.

#ifndef AppVersion
  #error AppVersion is not defined: pass /DAppVersion=<version> (build.bat reads it from the csproj).
#endif

#define AppName "AI-Usage"
#define AppPublisher "BGCoding"
#define AppExeName "AI-Usage.exe"
#define AppUrl "https://github.com/wbgcoding/AI-Usage"

#define PayloadX64 AddBackslash(SourcePath) + "..\build\publish\win-x64\AI-Usage.exe"
#define PayloadArm64 AddBackslash(SourcePath) + "..\build\publish\win-arm64\AI-Usage.exe"

; Size of the file that actually gets installed, read from the real payload at compile time so the
; figure can never drift from what ships. Exactly one of the two single-file exes is installed and
; they differ by a few MB, so the larger one is the honest estimate.
#define PayloadSize FileSize(PayloadX64)
#if FileSize(PayloadArm64) > PayloadSize
  #define PayloadSize FileSize(PayloadArm64)
#endif
#if PayloadSize < 0
  #define PayloadSize 0
#endif

[Setup]
AppId={{9FF5FEED-5C44-428A-97A9-028E7614B137}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppCopyright=© 2026 BGCoding
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
VersionInfoVersion={#AppVersion}

DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes

; Shows its own page between Welcome and the folder page, in both languages (Inno picks the
; matching text automatically); the file itself is the plain MIT licence, the same one linked from
; README.md.
LicenseFile=..\LICENSE

; Always show the folder page. The default (auto) SKIPS it once a previous install is detected and
; reuses that folder - which is exactly why picking a folder for a portable copy would appear to do
; nothing after the app had been installed once.
DisableDirPage=no

; Reuse the folder of an existing installation when Setup runs with no wizard at all.
UsePreviousAppDir=yes

; Updating an existing installation is a normal case, and the folder page is prefilled with the
; folder that installation really lives in (see CurPageChanged), so there is nothing left to warn
; about. Portable would hit the warning on every single run too: its default is the folder Setup
; was started from, which by definition exists.
DirExistsWarning=no

; A portable copy leaves nothing behind: no uninstaller files beside the exe, no Programs and
; Features entry. Both directives take a scripted boolean, evaluated when the install runs, so
; they follow the checkbox on the directory page.
Uninstallable=not IsPortableMode
CreateUninstallRegKey=not IsPortableMode

; Per-machine or per-user is its own choice, separate from the standard/portable one on the
; directory page - Inno's own built-in dialog asks it, right before Setup's language page. "lowest" is the baseline
; (a deliberate design choice): admin is requested only if the user actually picks "for all users"
; in that dialog, never upfront. PrivilegesRequiredOverridesAllowed still shows both choices; "lowest"
; is also what makes Inno's compiler stop warning about this script's HKCU (per-user) entries,
; since with "admin" as the baseline it otherwise flags them as a possible privilege mismatch even
; though the runtime override already handles both cases correctly.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

; Without this, Inno reuses the scope of an existing installation of this AppId and never asks
; again. An unattended run still gets a deterministic answer: Inno itself falls back to the
; previous scope once /CURRENTUSER or /ALLUSERS is passed on the command line.
UsePreviousPrivileges=no

OutputDir=..\dist
OutputBaseFilename=Setup-AI-Usage-{#AppVersion}
SetupIconFile=..\src\AiUsage\Assets\app.ico
UninstallDisplayIcon={code:GetAppExePath}
UninstallDisplayName={#AppName}

#if PayloadSize > 0
ExtraDiskSpaceRequired={#PayloadSize}
UninstallDisplaySize={#PayloadSize}
#endif

Compression=lzma2/ultra64
LZMAUseSeparateProcess=yes
SolidCompression=yes
WizardStyle=modern

; The generated log is copied out to a known, bounded location in CurStepChanged below. Setup leaves
; its own copy in the temp folder when it exits, so DeinitializeSetup removes that one once the
; process is gone (portable mode keeps no log at all).
SetupLogging=yes

MinVersion=10.0.22621
ArchitecturesAllowed=x64compatible arm64
ArchitecturesInstallIn64BitMode=x64compatible arm64

; Reinstalling/updating over a running copy: closed via the Restart Manager without asking first
; (force rather than yes - yes stops on a wizard page listing the running copy and waits for a
; click, which is a question with exactly one sensible answer), and NOT restarted through it: the
; app is brought back explicitly in [Run] instead, guarded on WasAppRunning so a silent reinstall
; does not leave the user's tray icon gone.
CloseApplications=force
CloseApplicationsFilter=*.exe
RestartApplications=no

; Otherwise Setup's own language picker opens before any [Code] runs, ahead of the
; AllowSetForegroundWindow call below - the system's own UI language is used instead, silently.
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "it"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "nl"; MessagesFile: "compiler:Languages\Dutch.isl"
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "ro"; MessagesFile: "Languages\Romanian.isl"
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "zhhans"; MessagesFile: "Languages\ChineseSimplified.isl"

[CustomMessages]
en.AutostartTask=Start {#AppName} automatically when I sign in to Windows
en.DesktopShortcutTask=Create a desktop shortcut
en.LaunchAfter=Launch {#AppName} now
en.PortableCheck=Portable
en.PortableDirDescription=Choose a folder for the portable copy of {#AppName}. Setup suggests a folder of its own next to this installer and places {#AppExeName} into it. Nothing else is written to this PC.
en.SourceLink=Source code and issues: github.com/wbgcoding/AI-Usage
en.RuntimeComponent=Required component
en.RuntimeNeeded=AI-Usage needs the .NET 10 Desktop Runtime from Microsoft. Setup downloads and installs it now (about 60 MB).
en.RuntimeInstalling=Downloading and installing the .NET 10 Desktop Runtime. Windows asks for permission once the download is done.
en.RuntimeFailed=The .NET Desktop Runtime could not be installed. Install it from https://dotnet.microsoft.com/download/dotnet/10.0 and start setup again.
en.UpdateDirDescription={#AppName} is already installed on this PC and will be updated in the folder shown below.
en.RemoveDataQuestion=Also remove {#AppName}'s saved settings, history and browser sign-ins for the current user (%APPDATA%\{#AppName}\ and %LOCALAPPDATA%\{#AppName}\)?
en.AppStillRunning={#AppName} is still running and could not be closed. Quit {#AppName} from its notification area icon (right-click, Exit), then start setup again.
en.DowngradeQuestion=Version {0} is already installed, and this installer carries the older version {1}. Continue anyway?
de.AutostartTask={#AppName} automatisch bei der Windows-Anmeldung starten
de.DesktopShortcutTask=Verknüpfung auf dem Desktop erstellen
de.LaunchAfter={#AppName} jetzt starten
de.PortableCheck=Portable
de.PortableDirDescription=Wählen Sie einen Ordner für die portable Version von {#AppName}. Setup schlägt einen eigenen Ordner neben diesem Installationsprogramm vor und legt {#AppExeName} darin ab. Sonst wird nichts auf diesem PC gespeichert.
de.SourceLink=Quelltext und Fehlerberichte: github.com/wbgcoding/AI-Usage
de.RuntimeComponent=Erforderliche Komponente
de.RuntimeNeeded=AI-Usage braucht die .NET 10 Desktop Runtime von Microsoft. Das Setup lädt sie jetzt herunter und installiert sie (etwa 60 MB).
de.RuntimeInstalling=Die .NET 10 Desktop Runtime wird heruntergeladen und installiert. Windows fragt nach der Erlaubnis, sobald der Download fertig ist.
de.RuntimeFailed=Die .NET Desktop Runtime ließ sich nicht installieren. Installieren Sie sie von https://dotnet.microsoft.com/download/dotnet/10.0 und starten Sie das Setup erneut.
de.UpdateDirDescription={#AppName} ist auf diesem PC bereits installiert und wird im unten angezeigten Ordner aktualisiert.
de.RemoveDataQuestion=Sollen auch die gespeicherten Einstellungen, der Verlauf und die Browser-Anmeldungen von {#AppName} für den aktuellen Benutzer (%APPDATA%\{#AppName}\ und %LOCALAPPDATA%\{#AppName}\) entfernt werden?
de.AppStillRunning={#AppName} läuft noch und ließ sich nicht beenden. Beenden Sie {#AppName} über das Symbol im Infobereich (Rechtsklick, Beenden) und starten Sie das Setup dann erneut.
de.DowngradeQuestion=Version {0} ist bereits installiert, dieses Installationsprogramm enthält die ältere Version {1}. Trotzdem fortfahren?
es.AutostartTask=Iniciar {#AppName} automáticamente al iniciar sesión en Windows
es.DesktopShortcutTask=Crear un acceso directo en el escritorio
es.LaunchAfter=Iniciar {#AppName} ahora
es.PortableCheck=Portátil
es.PortableDirDescription=Elija una carpeta para la copia portátil de {#AppName}. El instalador propone una carpeta propia junto a este instalador y coloca {#AppExeName} en ella. No se escribe nada más en este equipo.
es.SourceLink=Código fuente e incidencias: github.com/wbgcoding/AI-Usage
es.RuntimeComponent=Componente necesario
es.RuntimeNeeded=AI-Usage necesita .NET 10 Desktop Runtime de Microsoft. El instalador lo descarga e instala ahora (unos 60 MB).
es.RuntimeInstalling=Descargando e instalando .NET 10 Desktop Runtime. Windows pedirá permiso cuando termine la descarga.
es.RuntimeFailed=No se pudo instalar .NET Desktop Runtime. Instálelo desde https://dotnet.microsoft.com/download/dotnet/10.0 y vuelva a iniciar el instalador.
es.UpdateDirDescription={#AppName} ya está instalado en este equipo y se actualizará en la carpeta indicada abajo.
es.RemoveDataQuestion=¿Eliminar también la configuración guardada, el historial y los inicios de sesión del navegador de {#AppName} para el usuario actual (%APPDATA%\{#AppName}\ y %LOCALAPPDATA%\{#AppName}\)?
es.AppStillRunning={#AppName} sigue en ejecución y no se pudo cerrar. Cierre {#AppName} desde su icono en el área de notificación (clic derecho, Salir) y vuelva a iniciar el instalador.
es.DowngradeQuestion=La versión {0} ya está instalada y este instalador contiene la versión anterior {1}. ¿Continuar de todos modos?
fr.AutostartTask=Démarrer {#AppName} automatiquement à l'ouverture de session Windows
fr.DesktopShortcutTask=Créer un raccourci sur le bureau
fr.LaunchAfter=Lancer {#AppName} maintenant
fr.PortableCheck=Portable
fr.PortableDirDescription=Choisissez un dossier pour la copie portable de {#AppName}. L'installation propose un dossier dédié à côté de ce programme d'installation et y place {#AppExeName}. Rien d'autre n'est écrit sur ce PC.
fr.SourceLink=Code source et signalements : github.com/wbgcoding/AI-Usage
fr.RuntimeComponent=Composant requis
fr.RuntimeNeeded=AI-Usage a besoin du .NET 10 Desktop Runtime de Microsoft. L'installation le télécharge et l'installe maintenant (environ 60 Mo).
fr.RuntimeInstalling=Téléchargement et installation du .NET 10 Desktop Runtime. Windows demande l'autorisation une fois le téléchargement terminé.
fr.RuntimeFailed=Le .NET Desktop Runtime n'a pas pu être installé. Installez-le depuis https://dotnet.microsoft.com/download/dotnet/10.0 puis relancez l'installation.
fr.UpdateDirDescription={#AppName} est déjà installé sur ce PC et sera mis à jour dans le dossier ci-dessous.
fr.RemoveDataQuestion=Supprimer aussi les paramètres enregistrés, l'historique et les connexions du navigateur de {#AppName} pour l'utilisateur actuel (%APPDATA%\{#AppName}\ et %LOCALAPPDATA%\{#AppName}\) ?
fr.AppStillRunning={#AppName} est toujours en cours d'exécution et n'a pas pu être fermé. Quittez {#AppName} depuis son icône dans la zone de notification (clic droit, Quitter), puis relancez l'installation.
fr.DowngradeQuestion=La version {0} est déjà installée et ce programme d'installation contient la version plus ancienne {1}. Continuer quand même ?
it.AutostartTask=Avvia {#AppName} automaticamente all'accesso a Windows
it.DesktopShortcutTask=Crea un collegamento sul desktop
it.LaunchAfter=Avvia {#AppName} ora
it.PortableCheck=Portatile
it.PortableDirDescription=Scegli una cartella per la copia portatile di {#AppName}. L'installazione propone una cartella dedicata accanto a questo programma di installazione e vi inserisce {#AppExeName}. Nient'altro viene scritto su questo PC.
it.SourceLink=Codice sorgente e segnalazioni: github.com/wbgcoding/AI-Usage
it.RuntimeComponent=Componente necessario
it.RuntimeNeeded=AI-Usage richiede .NET 10 Desktop Runtime di Microsoft. L'installazione lo scarica e lo installa ora (circa 60 MB).
it.RuntimeInstalling=Download e installazione di .NET 10 Desktop Runtime in corso. Windows chiederà l'autorizzazione al termine del download.
it.RuntimeFailed=Impossibile installare .NET Desktop Runtime. Installalo da https://dotnet.microsoft.com/download/dotnet/10.0 e riavvia l'installazione.
it.UpdateDirDescription={#AppName} è già installato su questo PC e verrà aggiornato nella cartella indicata qui sotto.
it.RemoveDataQuestion=Rimuovere anche le impostazioni salvate, la cronologia e gli accessi del browser di {#AppName} per l'utente corrente (%APPDATA%\{#AppName}\ e %LOCALAPPDATA%\{#AppName}\)?
it.AppStillRunning={#AppName} è ancora in esecuzione e non è stato possibile chiuderlo. Chiudi {#AppName} dalla sua icona nell'area di notifica (clic destro, Esci), poi riavvia l'installazione.
it.DowngradeQuestion=La versione {0} è già installata e questo programma di installazione contiene la versione precedente {1}. Continuare comunque?
nl.AutostartTask={#AppName} automatisch starten bij aanmelden bij Windows
nl.DesktopShortcutTask=Een snelkoppeling op het bureaublad maken
nl.LaunchAfter={#AppName} nu starten
nl.PortableCheck=Draagbaar
nl.PortableDirDescription=Kies een map voor de draagbare versie van {#AppName}. Setup stelt een eigen map naast dit installatieprogramma voor en plaatst {#AppExeName} daarin. Verder wordt niets op deze pc opgeslagen.
nl.SourceLink=Broncode en meldingen: github.com/wbgcoding/AI-Usage
nl.RuntimeComponent=Vereist onderdeel
nl.RuntimeNeeded=AI-Usage heeft de .NET 10 Desktop Runtime van Microsoft nodig. Setup downloadt en installeert die nu (ongeveer 60 MB).
nl.RuntimeInstalling=De .NET 10 Desktop Runtime wordt gedownload en geïnstalleerd. Windows vraagt om toestemming zodra de download klaar is.
nl.RuntimeFailed=De .NET Desktop Runtime kon niet worden geïnstalleerd. Installeer die via https://dotnet.microsoft.com/download/dotnet/10.0 en start Setup opnieuw.
nl.UpdateDirDescription={#AppName} is al op deze pc geïnstalleerd en wordt bijgewerkt in de map hieronder.
nl.RemoveDataQuestion=Ook de opgeslagen instellingen, geschiedenis en browseraanmeldingen van {#AppName} voor de huidige gebruiker verwijderen (%APPDATA%\{#AppName}\ en %LOCALAPPDATA%\{#AppName}\)?
nl.AppStillRunning={#AppName} is nog actief en kon niet worden afgesloten. Sluit {#AppName} af via het pictogram in het systeemvak (rechtsklik, Afsluiten) en start Setup daarna opnieuw.
nl.DowngradeQuestion=Versie {0} is al geïnstalleerd en dit installatieprogramma bevat de oudere versie {1}. Toch doorgaan?
pl.AutostartTask=Uruchamiaj {#AppName} automatycznie po zalogowaniu do systemu Windows
pl.DesktopShortcutTask=Utwórz skrót na pulpicie
pl.LaunchAfter=Uruchom {#AppName} teraz
pl.PortableCheck=Wersja przenośna
pl.PortableDirDescription=Wybierz folder dla przenośnej kopii {#AppName}. Instalator proponuje osobny folder obok tego instalatora i umieszcza w nim {#AppExeName}. Nic więcej nie jest zapisywane na tym komputerze.
pl.SourceLink=Kod źródłowy i zgłoszenia: github.com/wbgcoding/AI-Usage
pl.RuntimeComponent=Wymagany składnik
pl.RuntimeNeeded=AI-Usage wymaga środowiska .NET 10 Desktop Runtime firmy Microsoft. Instalator pobierze je i zainstaluje teraz (około 60 MB).
pl.RuntimeInstalling=Trwa pobieranie i instalowanie .NET 10 Desktop Runtime. Po zakończeniu pobierania system Windows poprosi o zgodę.
pl.RuntimeFailed=Nie udało się zainstalować .NET Desktop Runtime. Zainstaluj je ze strony https://dotnet.microsoft.com/download/dotnet/10.0 i uruchom instalator ponownie.
pl.UpdateDirDescription={#AppName} jest już zainstalowany na tym komputerze i zostanie zaktualizowany w folderze pokazanym poniżej.
pl.RemoveDataQuestion=Czy usunąć także zapisane ustawienia, historię i logowania przeglądarki {#AppName} dla bieżącego użytkownika (%APPDATA%\{#AppName}\ i %LOCALAPPDATA%\{#AppName}\)?
pl.AppStillRunning={#AppName} nadal działa i nie udało się go zamknąć. Zamknij {#AppName} za pomocą ikony w obszarze powiadomień (prawy przycisk, Zakończ), a następnie uruchom instalator ponownie.
pl.DowngradeQuestion=Wersja {0} jest już zainstalowana, a ten instalator zawiera starszą wersję {1}. Czy mimo to kontynuować?
ptbr.AutostartTask=Iniciar o {#AppName} automaticamente ao entrar no Windows
ptbr.DesktopShortcutTask=Criar um atalho na área de trabalho
ptbr.LaunchAfter=Iniciar o {#AppName} agora
ptbr.PortableCheck=Portátil
ptbr.PortableDirDescription=Escolha uma pasta para a cópia portátil do {#AppName}. O instalador sugere uma pasta própria ao lado deste instalador e coloca o {#AppExeName} nela. Nada mais é gravado neste PC.
ptbr.SourceLink=Código-fonte e relatos de problemas: github.com/wbgcoding/AI-Usage
ptbr.RuntimeComponent=Componente necessário
ptbr.RuntimeNeeded=O AI-Usage precisa do .NET 10 Desktop Runtime da Microsoft. O instalador vai baixá-lo e instalá-lo agora (cerca de 60 MB).
ptbr.RuntimeInstalling=Baixando e instalando o .NET 10 Desktop Runtime. O Windows pedirá permissão quando o download terminar.
ptbr.RuntimeFailed=Não foi possível instalar o .NET Desktop Runtime. Instale-o em https://dotnet.microsoft.com/download/dotnet/10.0 e inicie o instalador novamente.
ptbr.UpdateDirDescription=O {#AppName} já está instalado neste PC e será atualizado na pasta mostrada abaixo.
ptbr.RemoveDataQuestion=Remover também as configurações salvas, o histórico e os logins do navegador do {#AppName} para o usuário atual (%APPDATA%\{#AppName}\ e %LOCALAPPDATA%\{#AppName}\)?
ptbr.AppStillRunning=O {#AppName} ainda está em execução e não pôde ser fechado. Feche o {#AppName} pelo ícone na área de notificação (clique direito, Sair) e inicie o instalador novamente.
ptbr.DowngradeQuestion=A versão {0} já está instalada e este instalador contém a versão mais antiga {1}. Continuar mesmo assim?
ro.AutostartTask=Pornește {#AppName} automat la conectarea în Windows
ro.DesktopShortcutTask=Creează o comandă rapidă pe desktop
ro.LaunchAfter=Pornește {#AppName} acum
ro.PortableCheck=Portabil
ro.PortableDirDescription=Alegeți un dosar pentru copia portabilă a {#AppName}. Instalarea propune un dosar separat lângă acest program de instalare și pune {#AppExeName} în el. Nimic altceva nu este scris pe acest PC.
ro.SourceLink=Cod sursă și raportări: github.com/wbgcoding/AI-Usage
ro.RuntimeComponent=Componentă necesară
ro.RuntimeNeeded=AI-Usage are nevoie de .NET 10 Desktop Runtime de la Microsoft. Instalarea îl descarcă și îl instalează acum (aproximativ 60 MB).
ro.RuntimeInstalling=Se descarcă și se instalează .NET 10 Desktop Runtime. Windows va cere permisiunea după terminarea descărcării.
ro.RuntimeFailed=Nu s-a putut instala .NET Desktop Runtime. Instalați-l de la https://dotnet.microsoft.com/download/dotnet/10.0 și porniți din nou instalarea.
ro.UpdateDirDescription={#AppName} este deja instalat pe acest PC și va fi actualizat în dosarul de mai jos.
ro.RemoveDataQuestion=Eliminați și setările salvate, istoricul și autentificările din browser ale {#AppName} pentru utilizatorul curent (%APPDATA%\{#AppName}\ și %LOCALAPPDATA%\{#AppName}\)?
ro.AppStillRunning={#AppName} încă rulează și nu a putut fi închis. Închideți {#AppName} din pictograma din zona de notificare (clic dreapta, Ieșire), apoi porniți din nou instalarea.
ro.DowngradeQuestion=Versiunea {0} este deja instalată, iar acest program de instalare conține versiunea mai veche {1}. Continuați oricum?
tr.AutostartTask=Windows'ta oturum açtığımda {#AppName} otomatik olarak başlasın
tr.DesktopShortcutTask=Masaüstü kısayolu oluştur
tr.LaunchAfter={#AppName} şimdi başlat
tr.PortableCheck=Taşınabilir
tr.PortableDirDescription={#AppName} taşınabilir kopyası için bir klasör seçin. Kurulum, bu yükleyicinin yanında ayrı bir klasör önerir ve {#AppExeName} dosyasını oraya koyar. Bu bilgisayara başka hiçbir şey yazılmaz.
tr.SourceLink=Kaynak kod ve sorun bildirimleri: github.com/wbgcoding/AI-Usage
tr.RuntimeComponent=Gerekli bileşen
tr.RuntimeNeeded=AI-Usage, Microsoft'un .NET 10 Desktop Runtime bileşenine ihtiyaç duyar. Kurulum bunu şimdi indirip yükler (yaklaşık 60 MB).
tr.RuntimeInstalling=.NET 10 Desktop Runtime indiriliyor ve yükleniyor. İndirme bittiğinde Windows izin isteyecek.
tr.RuntimeFailed=.NET Desktop Runtime yüklenemedi. https://dotnet.microsoft.com/download/dotnet/10.0 adresinden yükleyin ve kurulumu yeniden başlatın.
tr.UpdateDirDescription={#AppName} bu bilgisayarda zaten yüklü ve aşağıda gösterilen klasörde güncellenecek.
tr.RemoveDataQuestion={#AppName} uygulamasının geçerli kullanıcı için kayıtlı ayarları, geçmişi ve tarayıcı oturumları da kaldırılsın mı (%APPDATA%\{#AppName}\ ve %LOCALAPPDATA%\{#AppName}\)?
tr.AppStillRunning={#AppName} hâlâ çalışıyor ve kapatılamadı. {#AppName} uygulamasını bildirim alanındaki simgesinden kapatın (sağ tık, Çıkış) ve kurulumu yeniden başlatın.
tr.DowngradeQuestion=Sürüm {0} zaten yüklü ve bu yükleyici daha eski olan {1} sürümünü içeriyor. Yine de devam edilsin mi?
ja.AutostartTask=Windows へのサインイン時に {#AppName} を自動的に起動する
ja.DesktopShortcutTask=デスクトップにショートカットを作成する
ja.LaunchAfter={#AppName} を今すぐ起動する
ja.PortableCheck=ポータブル
ja.PortableDirDescription={#AppName} のポータブル版を置くフォルダーを選んでください。セットアップはこのインストーラーの隣に専用のフォルダーを提案し、そこに {#AppExeName} を置きます。この PC にはほかに何も書き込みません。
ja.SourceLink=ソースコードと問題の報告: github.com/wbgcoding/AI-Usage
ja.RuntimeComponent=必要なコンポーネント
ja.RuntimeNeeded=AI-Usage には Microsoft の .NET 10 Desktop Runtime が必要です。セットアップが今すぐダウンロードしてインストールします (約 60 MB)。
ja.RuntimeInstalling=.NET 10 Desktop Runtime をダウンロードしてインストールしています。ダウンロードが終わると Windows が許可を求めます。
ja.RuntimeFailed=.NET Desktop Runtime をインストールできませんでした。https://dotnet.microsoft.com/download/dotnet/10.0 からインストールし、セットアップをもう一度起動してください。
ja.UpdateDirDescription={#AppName} はこの PC に既にインストールされています。下のフォルダーで更新されます。
ja.RemoveDataQuestion=現在のユーザーの {#AppName} の保存済み設定、履歴、ブラウザーのサインイン (%APPDATA%\{#AppName}\ と %LOCALAPPDATA%\{#AppName}\) も削除しますか?
ja.AppStillRunning={#AppName} はまだ実行中で、終了できませんでした。通知領域のアイコンから {#AppName} を終了し (右クリック、終了)、セットアップをもう一度起動してください。
ja.DowngradeQuestion=バージョン {0} が既にインストールされていますが、このインストーラーには古いバージョン {1} が含まれています。続行しますか?
zhhans.AutostartTask=登录 Windows 时自动启动 {#AppName}
zhhans.DesktopShortcutTask=创建桌面快捷方式
zhhans.LaunchAfter=立即启动 {#AppName}
zhhans.PortableCheck=便携版
zhhans.PortableDirDescription=请为 {#AppName} 的便携版选择一个文件夹。安装程序会在此安装程序旁建议一个单独的文件夹，并将 {#AppExeName} 放入其中。不会向此电脑写入其他任何内容。
zhhans.SourceLink=源代码和问题反馈: github.com/wbgcoding/AI-Usage
zhhans.RuntimeComponent=必需组件
zhhans.RuntimeNeeded=AI-Usage 需要 Microsoft 的 .NET 10 Desktop Runtime。安装程序现在会下载并安装它 (约 60 MB)。
zhhans.RuntimeInstalling=正在下载并安装 .NET 10 Desktop Runtime。下载完成后 Windows 会请求权限。
zhhans.RuntimeFailed=无法安装 .NET Desktop Runtime。请从 https://dotnet.microsoft.com/download/dotnet/10.0 安装，然后重新启动安装程序。
zhhans.UpdateDirDescription={#AppName} 已安装在此电脑上，将在下方显示的文件夹中更新。
zhhans.RemoveDataQuestion=是否同时删除当前用户的 {#AppName} 已保存设置、历史记录和浏览器登录 (%APPDATA%\{#AppName}\ 和 %LOCALAPPDATA%\{#AppName}\)?
zhhans.AppStillRunning={#AppName} 仍在运行，无法关闭。请通过通知区域中的图标退出 {#AppName} (右键单击，退出)，然后重新启动安装程序。
zhhans.DowngradeQuestion=已安装版本 {0}，而此安装程序包含较旧的版本 {1}。仍要继续吗?

[Files]
; The published single-file exe for the architecture being installed, taken from the build stage.
; In portable mode this one file is the entire installation - it goes straight into the chosen
; folder, with no subfolder and no uninstaller (Uninstallable above).
Source: "..\build\publish\win-x64\AI-Usage.exe"; DestDir: "{app}"; DestName: "{#AppExeName}"; \
    Check: not IsArm64; Flags: ignoreversion
Source: "..\build\publish\win-arm64\AI-Usage.exe"; DestDir: "{app}"; DestName: "{#AppExeName}"; \
    Check: IsArm64; Flags: ignoreversion

; The runtime step's script. Extracted to Setup's own temporary folder when needed, never installed.
Source: "RuntimeSetup.ps1"; Flags: dontcopy

[Icons]
; Portable mode has no Start Menu entry - it carries no Task or Registry entry of its own either,
; the same guard everywhere else that only applies to a standard installation.
Name: "{group}\{#AppName}"; Filename: "{code:GetAppExePath}"; Check: not IsPortableMode

[Run]
; All three finish-page choices are pre-ticked (no "unchecked" flag).
; Portable mode shows only "Launch now": autostart and the desktop shortcut carry
; Check: not IsPortableMode, same as the Start Menu entry and the registry entry below.
;
; Autostart is written by the APP itself (AutostartService.Enable), not from here - Setup's own
; HKCU is the hive of whoever approved the elevation prompt, which on a machine with a separate
; administrator account is not the person installing. runasoriginaluser puts the app back in the
; installing user's context, where its own HKCU is the right one. It writes the value and exits;
; nothing is shown.
; skipifsilent: an in-app update runs Setup silently and must not re-enable autostart the user turned off.
Filename: "{code:GetAppExePath}"; Description: "{cm:AutostartTask}"; Parameters: "--set-autostart"; \
    Flags: runhidden waituntilterminated postinstall skipifsilent runasoriginaluser; Check: not IsPortableMode
; The desktop shortcut is written by the app itself too (DesktopShortcutService.Create), for the
; same originaluser-context reason as autostart above. skipifsilent: an update must not bring back
; a shortcut the user deleted.
Filename: "{code:GetAppExePath}"; Description: "{cm:DesktopShortcutTask}"; \
    Parameters: "--create-desktop-shortcut"; \
    Flags: runhidden waituntilterminated postinstall skipifsilent runasoriginaluser; Check: not IsPortableMode
; runasoriginaluser: without it a per-machine install would start the app with Setup's admin
; token, and the app is required to run unelevated.
Filename: "{code:GetAppExePath}"; Description: "{cm:LaunchAfter}"; \
    Flags: nowait postinstall skipifsilent runasoriginaluser
; A dedicated relaunch switch instead of RestartApplications: only needed when no wizard was shown
; to offer the checkbox above, and only when the app was actually closed as part of this run
; (WasAppRunning, captured before CloseApplications acted).
Filename: "{code:GetAppExePath}"; Flags: nowait runasoriginaluser; \
    Check: WasAppRunning and WizardSilent and not IsPortableMode and not IsAdmin
; A setup the app itself started elevated has no original user to fall back to, so runasoriginaluser
; would bring the app back with the admin token. The shell starts it with the signed-in user's own.
Filename: "{win}\explorer.exe"; Parameters: """{code:GetAppExePath}"""; Flags: nowait; \
    Check: WasAppRunning and WizardSilent and not IsPortableMode and IsAdmin

[UninstallDelete]
; Same hive limitation as autostart above: on a per-machine install approved by a different
; administrator account, the shortcut was written to the installing user's desktop, which an
; elevated uninstall running under that administrator's own account cannot see. Not worked around.
; {userdesktop}, not {autodesktop}: on a per-machine install the latter is the Public desktop, where
; the app never writes its shortcut.
Type: files; Name: "{userdesktop}\{#AppName}.lnk"

[Registry]
; Creates nothing - the app writes the value itself (see [Run]). This entry exists only so
; uninstalling takes it away again. [UninstallRun] cannot do the same job: it has no
; runasoriginaluser flag, so it would look at the elevating account's hive rather than the user's.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; \
    ValueName: "AI-Usage"; Flags: uninsdeletevalue; Check: not IsPortableMode
; Task Manager records a disabled autostart entry here; the app clears it itself when re-enabled.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"; ValueType: none; \
    ValueName: "AI-Usage"; Flags: dontcreatekey uninsdeletevalue; Check: not IsPortableMode
; The app registers its notification identity itself on the first alert; this entry only removes it.
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\BGCoding.AI-Usage"; ValueType: none; \
    Flags: dontcreatekey uninsdeletekey; Check: not IsPortableMode

[Code]
const
  { Where Inno records a standard installation of this AppId - it appends "_is1" to the AppId. }
  UninstallKeyName =
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{9FF5FEED-5C44-428A-97A9-028E7614B137}_is1';
  AppPathValueName = 'Inno Setup: App Path';
  { Where the .NET installers record the shared runtimes they put on this PC: one value per
    installed version under the key of the processor type. }
  RuntimeKeyRoot = 'SOFTWARE\dotnet\Setup\InstalledVersions\';
  RuntimeKeyTail = '\sharedfx\Microsoft.WindowsDesktop.App';
  RuntimeUrlBase = 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-';

var
  { The portable checkbox lives directly on the built-in directory page: everything downstream
    (default folder, whether Icons/registry entries happen, whether an uninstaller is built at
    all) reads it rather than a Task, because a Task is only chosen AFTER the directory page in
    Inno's fixed page order - far too late to steer it. }
  PortableCheck: TNewCheckBox;
  { Whether the directory page's default folder text has been set for its first display yet - set
    once, so returning to the page (Back, then Next again) never overwrites a folder the user
    picked or typed themselves. }
  DirPageInitialized: Boolean;
  { Whether the finished page's own default text has already had the archive address appended. }
  FinishedLabelExtended: Boolean;
  { The directory page's own default wording, captured once before anything here overwrites it -
    SetupMessage(msgSelectDirDesc) cannot stand in for it: unlike the page's own default caption,
    it does not substitute the "[name]" token, so re-using it would leave a literal "[name]" on screen.
    Restored verbatim when returning to a plain standard
    install after visiting Portable or an update folder. }
  DefaultSelectDirCaption: String;
  HoldingFront: Boolean;
  FrontRequested: Boolean;
  { Captured in InitializeSetup, before CloseApplications can act - the only point at which "was
    the app running" can still be answered honestly. }
  AppWasRunning: Boolean;
  { Shown before the install when the runtime is missing, and the busy page while it is fetched. }
  RuntimePage: TOutputMsgWizardPage;
  RuntimeProgress: TOutputMarqueeProgressWizardPage;

{ The W form: Inno passes a String as UTF-16, which the A form would read as a one-letter title. }
function FindWindowExW(hParent: LongInt; hChildAfter: HWND; lpClassName: LongInt; lpWindowName: String): HWND;
  external 'FindWindowExW@user32.dll stdcall';

function GetClassNameW(Wnd: HWND; ClassName: String; MaxCount: Integer): Integer;
  external 'GetClassNameW@user32.dll stdcall';

function SetForegroundWindow(Wnd: HWND): BOOL;
  external 'SetForegroundWindow@user32.dll stdcall';

function GetForegroundWindow: HWND;
  external 'GetForegroundWindow@user32.dll stdcall';

function GetWindowThreadProcessId(Wnd: HWND; ProcessId: Longint): DWORD;
  external 'GetWindowThreadProcessId@user32.dll stdcall';

function GetCurrentThreadId: DWORD;
  external 'GetCurrentThreadId@kernel32.dll stdcall';

function AttachThreadInput(AttachTo, AttachFrom: DWORD; Attach: BOOL): BOOL;
  external 'AttachThreadInput@user32.dll stdcall';

function SwitchToThisWindow(Wnd: HWND; AltTab: BOOL): Longint;
  external 'SwitchToThisWindow@user32.dll stdcall';

function SetWindowPos(Wnd: HWND; WndInsertAfter: Longint; X, Y, Cx, Cy: Integer; Flags: UINT): BOOL;
  external 'SetWindowPos@user32.dll stdcall';

{ Lets Setup hand foreground activation rights to itself before the wizard window exists yet,
  so the later ForceForeground/BringWizardToFront calls are not refused by Windows. }
function AllowSetForegroundWindow(dwProcessId: DWORD): BOOL;
  external 'AllowSetForegroundWindow@user32.dll stdcall';

function OpenEventW(dwDesiredAccess: DWORD; bInheritHandle: BOOL; lpName: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';

function SetEvent(hEvent: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';

function CloseHandle(hObject: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

const
  EVENT_MODIFY_STATE = $2;
  AppExitEventName = 'Local\AI-Usage-Exit-9F3B2C7A';
  HWND_TOPMOST = -1;
  HWND_NOTOPMOST = -2;
  SWP_NOMOVE = $2;
  SWP_NOSIZE = $1;
  ASFW_ANY = $FFFFFFFF;

{ Windows refuses SetForegroundWindow to a process that is not already in front, which is exactly
  the position Setup is in when launched from a browser, Explorer or another app. This
  procedure attaches to the foreground thread's input for the call and, if that is not enough,
  switches to the window and toggles topmost. }
procedure ForceForeground(Wnd: HWND);
var
  ForegroundWnd: HWND;
  ForegroundThread, OwnThread: DWORD;
  Attached: BOOL;
begin
  ForegroundWnd := GetForegroundWindow;
  OwnThread := GetCurrentThreadId;
  Attached := False;

  if (ForegroundWnd <> 0) and (ForegroundWnd <> Wnd) then
  begin
    ForegroundThread := GetWindowThreadProcessId(ForegroundWnd, 0);
    if (ForegroundThread <> 0) and (ForegroundThread <> OwnThread) then
      Attached := AttachThreadInput(OwnThread, ForegroundThread, True);
  end;

  SetForegroundWindow(Wnd);

  if Attached then
    AttachThreadInput(OwnThread, ForegroundThread, False);

  if GetForegroundWindow <> Wnd then
  begin
    SwitchToThisWindow(Wnd, True);
    SetWindowPos(Wnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE or SWP_NOSIZE);
    SetWindowPos(Wnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE or SWP_NOSIZE);
  end;
end;

function IsArm64: Boolean;
begin
  Result := ProcessorArchitecture = paArm64;
end;

{ The processor type the app being installed runs as, spelled as in the runtime's registry key and
  in Microsoft's download address. }
function RuntimeArch: String;
begin
  if IsArm64 then
    Result := 'arm64'
  else
    Result := 'x64';
end;

{ Whether one registry view lists a released 10.x version under the runtime key AND that version
  is still on disk. The listing alone is not enough: uninstalling the runtime leaves its version
  values behind, so a PC without the runtime can still list it. A preview (a name with a dash) does
  not count, because the app does not roll forward onto one. On disk, a known file of the runtime
  has to be there, not just a folder. Both are looked up under the install location the installers
  record, or the standard one when none is recorded. }
function RuntimeListedIn(Root: Integer): Boolean;
var
  Names: TArrayOfString;
  Location: String;
  I: Integer;
begin
  Result := False;
  if not RegGetValueNames(Root, RuntimeKeyRoot + RuntimeArch + RuntimeKeyTail, Names) then
    Exit;
  if not RegQueryStringValue(Root, RuntimeKeyRoot + RuntimeArch, 'InstallLocation', Location)
     or (Location = '') then
    Location := ExpandConstant('{commonpf64}\dotnet');

  for I := 0 to GetArrayLength(Names) - 1 do
    if (Copy(Names[I], 1, 3) = '10.') and (Pos('-', Names[I]) = 0)
       and FileExists(AddBackslash(Location) + 'shared\Microsoft.WindowsDesktop.App\' + Names[I] +
                      '\PresentationFramework.dll') then
    begin
      Result := True;
      Exit;
    end;
end;

{ Whether a .NET 10 Desktop Runtime for this processor type is installed. Microsoft's installers
  are 32-bit programs and record the runtime in the 32-bit registry view (Wow6432Node), which is
  where a real PC has it; the 64-bit view is read too, for an installer that writes there. }
function DesktopRuntimeInstalled: Boolean;
begin
  Result := RuntimeListedIn(HKLM32) or RuntimeListedIn(HKLM64);
end;

{ Runs the download and install script and then asks the registry again - the runtime being there
  is what counts, not what the script or the installer reported. The script's own log goes into
  Setup's log. }
function InstallDesktopRuntime: Boolean;
var
  Script, LogPath, Parameters, LogText: String;
  ResultCode: Integer;
  LogContent: AnsiString;
begin
  Result := False;
  ExtractTemporaryFile('RuntimeSetup.ps1');
  Script := ExpandConstant('{tmp}\RuntimeSetup.ps1');
  LogPath := ExpandConstant('{tmp}\runtime-setup.log');
  Parameters :=
    '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "' + Script + '"' +
    ' -Url "' + RuntimeUrlBase + RuntimeArch + '.exe"' +
    ' -Folder "' + ExpandConstant('{tmp}') + '"' +
    ' -LogFile "' + LogPath + '"';

  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '',
       SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log('Runtime step: PowerShell could not be started.');
    Exit;
  end;

  if LoadStringFromFile(LogPath, LogContent) then
  begin
    LogText := LogContent;
    Log('Runtime step log:' + #13#10 + LogText);
  end;
  Log('Runtime step: script exit code ' + IntToStr(ResultCode));

  Result := (ResultCode = 0) and DesktopRuntimeInstalled;
end;

{ True once the user has ticked the portable checkbox on the directory page. False before the
  page has been seen at all, which is what a silent run needs: no wizard is shown there, so
  nothing is ticked and it always behaves like a standard installation. }
function IsPortableMode: Boolean;
begin
  Result := (PortableCheck <> nil) and PortableCheck.Checked;
end;

function GetAppExePath(Param: String): String;
begin
  Result := ExpandConstant('{app}\{#AppExeName}');
end;

{ The folder an existing standard installation lives in, or an empty string if there is none. Only
  the hive for the scope this run actually installs into is consulted: a per-user run finding a
  machine-wide installation would prefill a Program Files folder it cannot write to, and with both
  scopes present it would update the wrong one. }
function ExistingInstallDir: String;
var
  Hive: Integer;
begin
  Result := '';
  if IsAdminInstallMode then
    Hive := HKLM
  else
    Hive := HKCU;

  if not RegQueryStringValue(Hive, UninstallKeyName, AppPathValueName, Result) then
    Result := '';
  if (Result <> '') and not DirExists(Result) then
    Result := '';
end;

{ The version an existing standard installation of this AppId reports, or an empty string if
  there is none - read from the same hive ExistingInstallDir uses, for the same reason. Inno
  writes DisplayVersion into every uninstall key itself, so there is nothing of our own to keep
  in sync. }
function GetInstalledVersion: String;
var
  Hive: Integer;
begin
  Result := '';
  if IsAdminInstallMode then
    Hive := HKLM
  else
    Hive := HKCU;

  if not RegQueryStringValue(Hive, UninstallKeyName, 'DisplayVersion', Result) then
    Result := '';
end;

{ CustomMessage substitution only understands the message's own name, not parameters - the
  placeholders here are ours, filled in by hand. }
function FormatDowngradeQuestion(const InstalledVersion, OfferedVersion: String): String;
begin
  Result := CustomMessage('DowngradeQuestion');
  StringChangeEx(Result, '{0}', InstalledVersion, True);
  StringChangeEx(Result, '{1}', OfferedVersion, True);
end;

{ The directory page's text and suggested folder differ by mode: portable suggests the folder
  Setup itself was started from; a standard installation suggests the folder an existing
  installation already uses, and Program Files only when there is none. Called once when the page
  is first shown, and again on every tick/untick of the portable checkbox. }
procedure ApplyPortableSuggestion(Portable: Boolean);
var
  Existing: String;
begin
  if Portable then
  begin
    WizardForm.SelectDirLabel.Caption := CustomMessage('PortableDirDescription');
    WizardForm.DirEdit.Text := AddBackslash(ExpandConstant('{src}')) + '{#AppName}';
  end
  else
  begin
    Existing := ExistingInstallDir;
    if Existing <> '' then
    begin
      WizardForm.SelectDirLabel.Caption := CustomMessage('UpdateDirDescription');
      WizardForm.DirEdit.Text := Existing;
    end
    else
    begin
      WizardForm.SelectDirLabel.Caption := DefaultSelectDirCaption;
      WizardForm.DirEdit.Text := ExpandConstant('{autopf}\{#AppName}');
    end;
  end;
end;

procedure PortableCheckClick(Sender: TObject);
begin
  ApplyPortableSuggestion(PortableCheck.Checked);
end;

{ True when a window titled like the app AND created by the app's own WPF host is open. The title
  alone also matches an Explorer window on a folder of that name. A WPF window's class name starts
  with "HwndWrapper[" followed by the process name. }
function IsAppWindowOpen: Boolean;
var
  Wnd: HWND;
  ClassName: String;
  Len: Integer;
begin
  Result := False;
  Wnd := FindWindowExW(0, 0, 0, '{#AppName}');
  while (Wnd <> 0) and not Result do
  begin
    SetLength(ClassName, 256);
    Len := GetClassNameW(Wnd, ClassName, 256);
    Result := (Len > 0) and (Pos('HwndWrapper[{#AppName}', Copy(ClassName, 1, Len)) = 1);
    Wnd := FindWindowExW(0, Wnd, 0, '{#AppName}');
  end;
end;

function InitializeSetup: Boolean;
var
  InstalledVersion: String;
  InstalledPacked, OfferedPacked: Int64;
begin
  Result := True;

  { Must happen before anything else here: grants the not-yet-created wizard window the right to
    take the foreground later, which Windows would otherwise refuse to a process that starts out
    behind whatever launched it. }
  AllowSetForegroundWindow(ASFW_ANY);

  { The one moment "was the app running" can still be answered honestly - CloseApplications acts
    between here and CurStepChanged. A window lookup (the app's own title and WPF host) rather than
    a process check, so a portable copy running from an unrelated folder does not falsely arm the
    relaunch. }
  AppWasRunning := IsAppWindowOpen;

  { An equal version continues as a repair, an offered version that is newer is the ordinary
    upgrade case - only an older offered version needs a question, defaulting to "no" so an
    unattended run never installs one silently. }
  InstalledVersion := GetInstalledVersion;
  if (InstalledVersion <> '') and StrToVersion(InstalledVersion, InstalledPacked)
     and StrToVersion('{#AppVersion}', OfferedPacked) then
  begin
    if ComparePackedVersion(OfferedPacked, InstalledPacked) < 0 then
      if SuppressibleMsgBox(FormatDowngradeQuestion(InstalledVersion, '{#AppVersion}'),
           mbConfirmation, MB_YESNO, IDNO) = IDNO then
        Result := False;
  end;
end;

procedure InitializeWizard;
begin
  RuntimePage := CreateOutputMsgPage(wpSelectDir, '.NET 10 Desktop Runtime',
    CustomMessage('RuntimeComponent'), CustomMessage('RuntimeNeeded'));
  RuntimeProgress := CreateOutputMarqueeProgressPage('.NET 10 Desktop Runtime', '');

  DefaultSelectDirCaption := WizardForm.SelectDirLabel.Caption;

  { WizardForm.SelectDirPage is a TNewNotebookPage, unlike the custom pages CreateCustomPage
    returns - it has no Surface, so the checkbox is parented directly to it and positioned by
    hand, below the existing folder edit and browse button. }
  PortableCheck := TNewCheckBox.Create(WizardForm);
  PortableCheck.Parent := WizardForm.SelectDirPage;
  PortableCheck.Caption := CustomMessage('PortableCheck');
  PortableCheck.Top := WizardForm.DirBrowseButton.Top + WizardForm.DirBrowseButton.Height + ScaleY(12);
  PortableCheck.Left := WizardForm.DirEdit.Left;
  PortableCheck.Width := WizardForm.SelectDirPage.Width - PortableCheck.Left;
  PortableCheck.OnClick := @PortableCheckClick;

  DirPageInitialized := False;
end;

{ The runtime page is only for a PC that lacks the runtime. }
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (RuntimePage <> nil) and (PageID = RuntimePage.ID) and DesktopRuntimeInstalled;
end;

{ Wrapped in quotes for a PowerShell single-quoted string. }
function PsQuote(const Value: String): String;
begin
  Result := Value;
  StringChangeEx(Result, '''', '''''', True);
  { Typographic quotes U+2018 to U+201B also end a PowerShell string. }
  StringChangeEx(Result, #$2018, #$2018 + #$2018, True);
  StringChangeEx(Result, #$2019, #$2019 + #$2019, True);
  StringChangeEx(Result, #$201A, #$201A + #$201A, True);
  StringChangeEx(Result, #$201B, #$201B + #$201B, True);
end;

{ An exclusive open fails while any process runs the file or still maps it. }
function ProgramFileInUse(const Path: String): Boolean;
var
  Stream: TFileStream;
begin
  Result := False;
  if not FileExists(Path) then
    Exit;
  try
    Stream := TFileStream.Create(Path, fmOpenReadWrite or fmShareExclusive);
    Stream.Free;
  except
    Result := True;
  end;
end;

function WaitUntilProgramFileFree(const Path: String; TimeoutMs: Integer): Boolean;
var
  Waited: Integer;
begin
  Waited := 0;
  while ProgramFileInUse(Path) and (Waited < TimeoutMs) do
  begin
    Sleep(250);
    Waited := Waited + 250;
  end;
  Result := not ProgramFileInUse(Path);
end;

var
  { Set once the Setup log was copied into the data folder, see CurStepChanged. }
  LogCopiedOut: Boolean;

{ The running copy listens on this event (SingleInstanceService.ExitEventName) and quits the
  ordinary way, saving its settings and index. False when no copy listens, e.g. an older version. }
function AskAppToQuit: Boolean;
var
  Handle: THandle;
begin
  Handle := OpenEventW(EVENT_MODIFY_STATE, False, AppExitEventName);
  Result := Handle <> 0;
  if Result then
  begin
    Result := SetEvent(Handle);
    CloseHandle(Handle);
  end;
end;

{ True when a process runs from exactly this exe. A scanner or sync client that merely holds the
  file open is not one, and the exit event is session-wide: signalling it then would quit an
  unrelated copy running from another folder. A PowerShell that cannot be run or answers oddly
  counts as running, which is the old behaviour. }
function IsCopyRunningFrom(const Exe: String): Boolean;
var
  ResultCode: Integer;
  Script: String;
begin
  Script :=
    '$p = ''' + PsQuote(Exe) + '''; ' +
    'if (Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $p }) { exit 1 } else { exit 0 }';
  if Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
          '-NoProfile -NonInteractive -Command "' + Script + '"', '',
          SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := ResultCode <> 0
  else
    Result := True;
end;

{ Matched by full path rather than image name: by name alone this would also end an unrelated
  portable copy running from a stick or another folder. }
procedure EndCopiesRunningFrom(const Exe: String);
var
  ResultCode: Integer;
  Script: String;
begin
  Script :=
    '$p = ''' + PsQuote(Exe) + '''; ' +
    'Get-Process -ErrorAction SilentlyContinue | ' +
    'Where-Object { $_.Path -eq $p } | Stop-Process -Force -ErrorAction SilentlyContinue';
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
       '-NoProfile -NonInteractive -Command "' + Script + '"', '',
       SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

{ The Restart Manager gives up as soon as anything else touches the file too (an antivirus scan
  shows up as "System"), and the copy then stops on "DeleteFile failed; code 5". So the running copy
  is closed here first: asked to quit, then ended, then the file is given time to be released. }
function FreeProgramFile(const Exe: String): Boolean;
begin
  Result := True;
  if not ProgramFileInUse(Exe) then
    Exit;

  if IsCopyRunningFrom(Exe) then
  begin
    Log('Program file in use; asking the running copy to quit.');
    if AskAppToQuit and WaitUntilProgramFileFree(Exe, 15000) then
      Exit;
  end
  else
    Log('Program file in use, but no copy runs from it; not signalling the exit event.');

  Log('Program file still in use; ending copies running from it.');
  EndCopiesRunningFrom(Exe);
  Result := WaitUntilProgramFileFree(Exe, 15000);
  if not Result then
    Log('Program file still in use after ending the running copy.');
end;

{ Last chance before any file is written. A missing runtime is fetched and installed here, in a
  wizard run and in a silent one (an in-app update) alike; a failure returns the message and Setup
  stops with the app untouched. A copy still running from the target folder is closed as well. }
function PrepareRuntime: String;
begin
  Result := '';
  if not WizardSilent then
  begin
    RuntimeProgress.SetText(CustomMessage('RuntimeInstalling'), '');
    RuntimeProgress.Show;
  end;
  try
    if not InstallDesktopRuntime then
      Result := CustomMessage('RuntimeFailed');
  finally
    if not WizardSilent then
      RuntimeProgress.Hide;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not DesktopRuntimeInstalled then
    Result := PrepareRuntime;
  if (Result = '') and not FreeProgramFile(ExpandConstant('{app}\{#AppExeName}')) then
    Result := CustomMessage('AppStillRunning');
end;

procedure WizardActivated(Sender: TObject);
begin
  if HoldingFront then
  begin
    HoldingFront := False;
    WizardForm.FormStyle := fsNormal;
  end;
end;

{ Setup starting behind the window that launched it looks like nothing happened at all - held on
  top and released only once it has actually been activated (see ForceForeground). }
procedure BringWizardToFront;
begin
  if FrontRequested then
    Exit;

  FrontRequested := True;
  HoldingFront := True;
  WizardForm.OnActivate := @WizardActivated;
  WizardForm.FormStyle := fsStayOnTop;
  WizardForm.BringToFront;
  ForceForeground(WizardForm.Handle);
end;

{ The directory page's default folder is set once, the first time it is shown - not on every
  visit, so going Back and Next again never throws away a folder the user picked. Every later
  change comes from the portable checkbox's own OnClick instead. The finished page gets the
  archive address appended to its own default text exactly once, the same one-shot guard. }
procedure CurPageChanged(CurPageID: Integer);
begin
  BringWizardToFront;

  if (CurPageID = wpFinished) and not FinishedLabelExtended then
  begin
    FinishedLabelExtended := True;
    WizardForm.FinishedLabel.Caption :=
      WizardForm.FinishedLabel.Caption + #13#10#13#10 + CustomMessage('SourceLink');
    Exit;
  end;

  if (CurPageID <> wpSelectDir) or DirPageInitialized then
    Exit;

  DirPageInitialized := True;
  ApplyPortableSuggestion(False);
end;

{ The auto-relaunch Check in [Run] reads this - only relevant to the standard (non-portable),
  silent path where no "launch now" checkbox was ever shown. The app updating itself exits before
  Setup looks for its window, so it passes /RELAUNCH=1 instead. }
function WasAppRunning: Boolean;
begin
  Result := AppWasRunning or (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;

{ Deletes every file in Folder matching "setup-*.log" beyond the newest KeepCount, sorted by name
  - safe because the timestamp in the name (yyyymmdd-hhnnss) sorts the same as the date it names. }
procedure PruneOldLogs(const Folder: String; KeepCount: Integer);
var
  FindRec: TFindRec;
  Names: TStringList;
  I: Integer;
begin
  Names := TStringList.Create;
  try
    if FindFirst(AddBackslash(Folder) + 'setup-*.log', FindRec) then
    begin
      try
        repeat
          Names.Add(FindRec.Name);
        until not FindNext(FindRec);
      finally
        FindClose(FindRec);
      end;
    end;

    Names.Sort;
    for I := 0 to Names.Count - 1 - KeepCount do
      DeleteFile(AddBackslash(Folder) + Names[I]);
  finally
    Names.Free;
  end;
end;

{ Setup's own SetupLogging copy stays in the temp folder after the process exits, so it is copied
  out here to a known, bounded location (and removed in DeinitializeSetup). The log constant is only
  meaningful from this step onward, once the log is complete. A brace constant must never appear
  inside a brace comment: its closing brace ends the comment early and the rest of the line is
  parsed as code. }
procedure CurStepChanged(CurStep: TSetupStep);
var
  LogFolder, DestFile: String;
begin
  { Portable mode promises that nothing else is written to this PC. }
  if (CurStep = ssDone) and not IsPortableMode then
  begin
    LogFolder := ExpandConstant('{localappdata}\{#AppName}\setup');
    if ForceDirectories(LogFolder) and FileExists(ExpandConstant('{log}')) then
    begin
      DestFile := AddBackslash(LogFolder) + 'setup-' +
        GetDateTimeString('yyyymmdd-hhnnss', #0, #0) + '.log';
      if CopyFile(ExpandConstant('{log}'), DestFile, False) then
      begin
        LogCopiedOut := True;
        PruneOldLogs(LogFolder, 5);
      end;
    end;
  end;
end;

{ Setup keeps its log file open until the process ends, so a hidden PowerShell removes it afterwards:
  it retries until the file lets go (or gives up after a minute). Only a log that was copied out
  goes, and the log of a portable run (which keeps none); a failed setup leaves its log in place for
  diagnosis. }
procedure DeinitializeSetup;
var
  ResultCode: Integer;
  LogFile, Script: String;
begin
  if not (LogCopiedOut or IsPortableMode) then
    Exit;
  LogFile := ExpandConstant('{log}');
  if (LogFile = '') or not FileExists(LogFile) then
    Exit;
  Script :=
    '$p = ''' + PsQuote(LogFile) + '''; ' +
    'for ($i = 0; $i -lt 120; $i++) { ' +
    'if (-not (Test-Path -LiteralPath $p)) { break }; ' +
    'try { Remove-Item -LiteralPath $p -Force -ErrorAction Stop; break } catch { Start-Sleep -Milliseconds 500 } }';
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
       '-NoProfile -NonInteractive -Command "' + Script + '"', '',
       SW_HIDE, ewNoWait, ResultCode);
end;

const
  { Written by the app into a data folder the user moved the data to; see AppPaths.DataMarkerFileName. }
  DataMarkerFile = 'ai-usage-data.marker';
  DataMarkerStart = 'AI-Usage data folder';
  NameChars = 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-';
  TempChars = 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-.';
  CorruptChars = '0123456789-';
  DateChars = '0123456789-';

{ True when Path is Root itself or lies inside it. }
function IsSameOrUnder(const Path, Root: String): Boolean;
var
  Prefix: String;
begin
  Result := False;
  if Root = '' then
    Exit;
  Prefix := AddBackslash(RemoveBackslash(Root));
  Result := CompareText(Copy(AddBackslash(Path), 1, Length(Prefix)), Prefix) = 0;
end;

{ The path without any trailing backslash, drive roots included ('C:\' becomes 'C:'). }
function TrimBackslashes(const Path: String): String;
begin
  Result := Path;
  while (Length(Result) > 0) and (Result[Length(Result)] = '\') do
    Delete(Result, Length(Result), 1);
end;

{ The data folder the app was moved to in Settings: the full path in location.txt of the default data
  folder, or '' when there is none or it is not a plain absolute path. Never a drive or share root,
  a folder that holds the default data folders, the user profile folder itself, nor anything inside
  Windows, Program Files or ProgramData: an elevated uninstall must not delete files there that
  another account could have planted the marker beside. }
function MovedDataDir(const PointerFile, DataDir, LocalDir: String): String;
var
  Raw: AnsiString;
  Path, Profile: String;
  I: Integer;
begin
  Result := '';
  if not LoadStringFromFile(PointerFile, Raw) then
    Exit;
  Path := Trim(String(UTF8Decode(Raw)));
  if Length(Path) < 4 then
    Exit;
  for I := 1 to Length(Path) do
    if (Path[I] < ' ') or (Pos(Path[I], '*?"<>|') > 0) then
      Exit;
  if not (((Path[2] = ':') and (Path[3] = '\')) or ((Path[1] = '\') and (Path[2] = '\'))) then
    Exit;
  Path := TrimBackslashes(ExpandFileName(Path));
  if (Length(Path) < 4) or (CompareText(Path, ExtractFileDrive(Path)) = 0) then
    Exit;
  if IsSameOrUnder(DataDir, Path) or IsSameOrUnder(LocalDir, Path) then
    Exit;
  Profile := TrimBackslashes(GetEnv('USERPROFILE'));
  if (Profile <> '') and (CompareText(Path, Profile) = 0) then
    Exit;
  if IsSameOrUnder(Path, ExpandConstant('{win}')) or IsSameOrUnder(Path, GetEnv('ProgramFiles'))
     or IsSameOrUnder(Path, GetEnv('ProgramFiles(x86)')) or IsSameOrUnder(Path, GetEnv('ProgramW6432'))
     or IsSameOrUnder(Path, ExpandConstant('{commonappdata}')) then
    Exit;
  Result := Path;
end;

{ True when the folder carries the marker the app wrote: only then is anything in it the app's to remove. }
function HasDataMarker(const Folder: String): Boolean;
var
  Raw: AnsiString;
begin
  Result := LoadStringFromFile(AddBackslash(Folder) + DataMarkerFile, Raw)
    and (Pos(DataMarkerStart, String(Raw)) = 1);
end;

{ Deletes one file by its exact name (a link is removed itself, never followed). }
procedure DeleteOwnFile(const Folder, Name: String);
begin
  if FileExists(AddBackslash(Folder) + Name) then
    DeleteFile(AddBackslash(Folder) + Name);
end;

{ The names in Folder matching Pattern: files, or real folders (never a link) when Dirs is set. }
function ListEntries(const Folder, Pattern: String; Dirs: Boolean): TStringList;
var
  FindRec: TFindRec;
  IsDir, IsLink: Boolean;
begin
  Result := TStringList.Create;
  if FindFirst(AddBackslash(Folder) + Pattern, FindRec) then
  begin
    try
      repeat
        IsDir := (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0;
        IsLink := (FindRec.Attributes and FILE_ATTRIBUTE_REPARSE_POINT) <> 0;
        if Dirs then
        begin
          if IsDir and not IsLink then
            Result.Add(FindRec.Name);
        end
        else if not IsDir then
          Result.Add(FindRec.Name);
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

{ True when every character of Text is one of Allowed and its length is within the bounds. }
function ConsistsOf(const Text, Allowed: String; MinLen, MaxLen: Integer): Boolean;
var
  I: Integer;
begin
  Result := (Length(Text) >= MinLen) and (Length(Text) <= MaxLen);
  if Result then
    for I := 1 to Length(Text) do
      if Pos(Text[I], Allowed) = 0 then
        Result := False;
end;

{ Deletes the files of Folder named Prefix + something + Suffix where the something is made of the
  allowed characters only and, when given, holding Contains (the app's own naming schemes, never a file of
  the user's that merely looks alike). }
procedure DeleteOwnFiles(const Folder, Prefix, Suffix, Allowed, Contains: String; MinLen, MaxLen: Integer);
var
  Names: TStringList;
  Name, Middle: String;
  I: Integer;
begin
  Names := ListEntries(Folder, Prefix + '*' + Suffix, False);
  try
    for I := 0 to Names.Count - 1 do
    begin
      Name := Names[I];
      if (Length(Name) >= Length(Prefix) + Length(Suffix))
         and (CompareText(Copy(Name, 1, Length(Prefix)), Prefix) = 0)
         and (CompareText(Copy(Name, Length(Name) - Length(Suffix) + 1, Length(Suffix)), Suffix) = 0) then
      begin
        Middle := Copy(Name, Length(Prefix) + 1, Length(Name) - Length(Prefix) - Length(Suffix));
        if ConsistsOf(Middle, Allowed, MinLen, MaxLen) and ((Contains = '') or (Pos(Contains, Middle) > 0)) then
          DeleteFile(AddBackslash(Folder) + Name);
      end;
    end;
  finally
    Names.Free;
  end;
end;

{ A file the app writes through a temporary name beside it: Name.<something>.tmp. }
procedure DeleteOwnTemps(const Folder, Name: String);
begin
  DeleteOwnFiles(Folder, Name + '.', '.tmp', TempChars, '', 1, 40);
end;

{ The copies the app sets aside of a damaged file: Name.corrupt-yyyymmdd-hhmmss, with -n appended when
  the name was taken, and for the index the -wal, -shm and -journal files that travel with it. }
procedure DeleteOwnCorruptCopies(const Folder, Name: String);
begin
  DeleteOwnFiles(Folder, Name + '.corrupt-', '', CorruptChars, '', 15, 24);
  DeleteOwnFiles(Folder, Name + '.corrupt-', '-wal', CorruptChars, '', 15, 24);
  DeleteOwnFiles(Folder, Name + '.corrupt-', '-shm', CorruptChars, '', 15, 24);
  DeleteOwnFiles(Folder, Name + '.corrupt-', '-journal', CorruptChars, '', 15, 24);
end;

{ Every file the app writes into a data folder (or a set-aside, staging or second-instance folder of it). }
procedure DeleteOwnDataFiles(const Folder: String);
begin
  DeleteOwnFile(Folder, 'settings.json');
  DeleteOwnFile(Folder, 'settings.json.bak');
  DeleteOwnFile(Folder, 'notifications.json');
  DeleteOwnFile(Folder, 'status.json');
  DeleteOwnFile(Folder, 'project-colors.json');
  DeleteOwnFile(Folder, 'stats-snapshot.json');
  DeleteOwnFile(Folder, 'stats.db');
  DeleteOwnFile(Folder, 'stats.db-wal');
  DeleteOwnFile(Folder, 'stats.db-shm');
  DeleteOwnFile(Folder, 'stats.db-journal');
  DeleteOwnFile(Folder, 'restore-pending.txt');
  DeleteOwnFile(Folder, 'restore-journal.json');
  DeleteOwnFile(Folder, 'restore-source.zip');
  DeleteOwnFile(Folder, 'location.txt');
  DeleteOwnFile(Folder, 'toast-icon.png');
  DeleteOwnTemps(Folder, 'settings.json');
  DeleteOwnTemps(Folder, 'notifications.json');
  DeleteOwnTemps(Folder, 'status.json');
  DeleteOwnTemps(Folder, 'project-colors.json');
  DeleteOwnTemps(Folder, 'restore-pending.txt');
  DeleteOwnTemps(Folder, 'restore-journal.json');
  DeleteOwnTemps(Folder, 'restore-source.zip');
  DeleteOwnFiles(Folder, 'history-', '.jsonl', NameChars, '', 1, 100);
  DeleteOwnFiles(Folder, 'history-', '.tmp', TempChars, '.jsonl.', 8, 150);
  DeleteOwnFiles(Folder, 'stats.v', '.bak', '0123456789', '', 1, 3);
  DeleteOwnFiles(Folder, 'stats.v', '.bak.tmp', '0123456789', '', 1, 3);
  DeleteOwnCorruptCopies(Folder, 'settings.json');
  DeleteOwnCorruptCopies(Folder, 'stats.db');
  DeleteOwnFile(Folder, 'restore-journal.json.bad');
end;

{ True for before-restore-yyyymmdd-hhmmss and before-restore-yyyymmdd-hhmmss-n (n up to three digits). }
function IsSetAsideName(const Name: String): Boolean;
var
  Rest: String;
begin
  Result := False;
  if CompareText(Copy(Name, 1, 15), 'before-restore-') <> 0 then
    Exit;
  Rest := Copy(Name, 16, Length(Name));
  if (Length(Rest) < 15) or (Rest[9] <> '-') then
    Exit;
  if not (ConsistsOf(Copy(Rest, 1, 8), '0123456789', 8, 8) and ConsistsOf(Copy(Rest, 10, 6), '0123456789', 6, 6)) then
    Exit;
  if Length(Rest) = 15 then
    Result := True
  else
    Result := (Length(Rest) <= 19) and (Rest[16] = '-') and ConsistsOf(Copy(Rest, 17, 3), '0123456789', 1, 3);
end;

{ Empties a sub-folder of what the app wrote there, then removes it if nothing else is left in it. }
procedure RemoveOwnSubFolder(const Folder, Name: String);
var
  Sub: String;
  Names: TStringList;
  Found: Boolean;
begin
  Names := ListEntries(Folder, Name, True);
  try
    Found := Names.Count > 0;
  finally
    Names.Free;
  end;
  if not Found then
    Exit;
  Sub := AddBackslash(Folder) + Name;
  if Name = 'logs' then
  begin
    DeleteOwnFile(Sub, 'app.log');
    DeleteOwnFiles(Sub, 'app.', '.log', '0123456789', '', 1, 3);
  end
  else if Name = 'cache' then
  begin
    DeleteOwnFiles(Sub, 'antigravity-', '.vscdb', TempChars, '', 1, 100);
    DeleteOwnFiles(Sub, 'antigravity-', '.vscdb-wal', TempChars, '', 1, 100);
    DeleteOwnFiles(Sub, 'antigravity-', '.vscdb-shm', TempChars, '', 1, 100);
    DeleteOwnFiles(Sub, 'antigravity-', '.vscdb-journal', TempChars, '', 1, 100);
  end
  else if Name = 'stats-backups' then
  begin
    { The weekly copies stats-yyyy-mm-dd.db and what a failed copy leaves: the .tmp and its sidecars. }
    DeleteOwnFiles(Sub, 'stats-', '.db', DateChars, '', 10, 10);
    DeleteOwnFiles(Sub, 'stats-', '.db.tmp', DateChars, '', 10, 10);
    DeleteOwnFiles(Sub, 'stats-', '.db.tmp-journal', DateChars, '', 10, 10);
    DeleteOwnFiles(Sub, 'stats-', '.db.tmp-wal', DateChars, '', 10, 10);
    DeleteOwnFiles(Sub, 'stats-', '.db.tmp-shm', DateChars, '', 10, 10);
  end
  else
  begin
    DeleteOwnDataFiles(Sub);
    DeleteOwnFile(Sub, DataMarkerFile);
  end;
  RemoveDir(Sub);
end;

{ Removes from a data folder only what the app itself writes there: its exact file names, the files of
  its own naming schemes inside its own sub-folders, then each emptied sub-folder. Never a recursive
  delete; whatever else lies there stays. The second-instance folder inside it holds the same kinds. }
procedure RemoveOwnEntries(const Folder: String; Nested: Boolean);
var
  Names: TStringList;
  I: Integer;
  Second: String;
begin
  DeleteOwnDataFiles(Folder);
  RemoveOwnSubFolder(Folder, 'logs');
  RemoveOwnSubFolder(Folder, 'restore-staging');
  RemoveOwnSubFolder(Folder, 'cache');
  RemoveOwnSubFolder(Folder, 'stats-backups');
  Names := ListEntries(Folder, 'before-restore-*', True);
  try
    for I := 0 to Names.Count - 1 do
      if IsSetAsideName(Names[I]) then
        RemoveOwnSubFolder(Folder, Names[I]);
  finally
    Names.Free;
  end;
  if not Nested then
  begin
    Second := AddBackslash(Folder) + 'second-instance';
    Names := ListEntries(Folder, 'second-instance', True);
    try
      if Names.Count > 0 then
      begin
        RemoveOwnEntries(Second, True);
        DeleteOwnFile(Second, DataMarkerFile);
        RemoveDir(Second);
      end;
    finally
      Names.Free;
    end;
  end;
end;

{ A data folder the user moved the data to. Touched only when it carries the marker the app wrote into it;
  the marker goes last, then the folder itself if nothing else is left. Files of the user, and the folder
  with them, stay. }
procedure RemoveOwnDataEntries(const Folder: String);
begin
  if not DirExists(Folder) or not HasDataMarker(Folder) then
    Exit;
  RemoveOwnEntries(Folder, False);
  DeleteOwnFile(Folder, DataMarkerFile);
  RemoveDir(Folder);
end;

{ Settings and history in %APPDATA% are the user's and are left behind by default, as Windows apps
  normally do - offered as an explicit, deselectable choice on uninstall
  rather than removed silently. Guarded on "not UninstallSilent": a message box that showed
  unconditionally would hang a silent/unattended uninstall waiting for a click nobody can give -
  the exact failure mode /SUPPRESSMSGBOXES does not prevent. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir, LocalDir, MovedDir, SecondDir: String;
begin
  { Uninstalling while the app runs blocks on files that cannot be deleted, and a silent uninstall
    has nobody to ask - so the app is closed first, always (see FreeProgramFile). This step comes
    after the confirmation question: answering No must leave the running app alone. A copy that
    cannot be closed is logged; the uninstaller then handles the locked file itself. }
  if CurUninstallStep = usUninstall then
    if not FreeProgramFile(ExpandConstant('{app}\{#AppExeName}')) then
      Log('The running copy could not be closed before the uninstall.');
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent then
  begin
    DataDir := ExpandConstant('{userappdata}\{#AppName}');
    LocalDir := ExpandConstant('{localappdata}\{#AppName}');
    if DirExists(DataDir) or DirExists(LocalDir) then
      if SuppressibleMsgBox(CustomMessage('RemoveDataQuestion'), mbConfirmation, MB_YESNO, IDNO) = IDYES then
      begin
        { A data folder moved in Settings is named by location.txt, which goes away with DataDir. }
        MovedDir := MovedDataDir(AddBackslash(DataDir) + 'location.txt', DataDir, LocalDir);
        SecondDir := MovedDataDir(AddBackslash(DataDir) + 'second-instance\location.txt', DataDir, LocalDir);
        DelTree(DataDir, True, True, True);
        { The browser profiles of the web providers (cookies, tokens) and the setup logs. }
        DelTree(LocalDir, True, True, True);
        if MovedDir <> '' then
          RemoveOwnDataEntries(MovedDir);
        if (SecondDir <> '') and (CompareText(SecondDir, MovedDir) <> 0) then
          RemoveOwnDataEntries(SecondDir);
      end;
  end;
end;
