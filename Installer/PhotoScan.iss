#define ProductName "PhotoScan Assist"
#define AppExe "PhotoScan.exe"
#ifndef PublishDir
  #error Define PublishDir using Build-Installer.ps1.
#endif
#ifndef ProductVersion
  #error Define ProductVersion using Build-Installer.ps1.
#endif
#define OllamaVersion "0.40.19"
#define OllamaUrl "https://github.com/ollama/ollama/releases/download/v" + OllamaVersion + "/OllamaSetup.exe"
#define OllamaHash "8b5714e2516809bd8b95d136d42846df2d98b87df514cd5508eb69b5e5f43143"

[Setup]
AppId={{04EB17BF-99D6-4A15-9EDF-21C61A68A3BB}
AppName={#ProductName}
AppVersion={#ProductVersion}
AppPublisher={#ProductName}
VersionInfoVersion={#ProductVersion}
VersionInfoDescription={#ProductName} Setup
DefaultDirName={autopf}\PhotoScan
DefaultGroupName={#ProductName}
UninstallDisplayIcon={app}\{#AppExe}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19045
OutputDir=out
OutputBaseFilename=PhotoScan-Setup
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "ocr"; Description: "{cm:OcrTask}"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#ProductName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#ProductName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#ProductName}}"; Flags: nowait postinstall runasoriginaluser skipifsilent unchecked

[CustomMessages]
en.OcrTask=Set up local text recognition (Ollama and model, internet required)
de.OcrTask=Lokale Texterkennung einrichten (Ollama und Modell, Internet nötig)
fr.OcrTask=Configurer la reconnaissance locale du texte (Ollama et modèle, Internet requis)
es.OcrTask=Configurar el reconocimiento de texto local (Ollama y modelo, requiere Internet)
ru.OcrTask=Настроить локальное распознавание текста (Ollama и модель, нужен интернет)
en.DownloadTitle=Downloading Ollama
de.DownloadTitle=Ollama wird heruntergeladen
fr.DownloadTitle=Téléchargement d’Ollama
es.DownloadTitle=Descargando Ollama
ru.DownloadTitle=Загрузка Ollama
en.DownloadSummary=Ollama is required for recognition. The download is about 1.8 GB.
de.DownloadSummary=Ollama wird für die Texterkennung benötigt. Der Download ist etwa 1,8 GB groß.
fr.DownloadSummary=La reconnaissance requiert Ollama. Le téléchargement fait environ 1,8 Go.
es.DownloadSummary=El reconocimiento requiere Ollama. La descarga ocupa unos 1,8 GB.
ru.DownloadSummary=Для распознавания требуется Ollama. Размер загрузки — около 1,8 ГБ.
en.InstallingOllama=Installing Ollama…
de.InstallingOllama=Ollama wird installiert…
fr.InstallingOllama=Installation d’Ollama…
es.InstallingOllama=Instalando Ollama…
ru.InstallingOllama=Установка Ollama…
en.PreparingModel=Preparing the local text recognition model…
de.PreparingModel=Das lokale Modell für die Texterkennung wird vorbereitet…
fr.PreparingModel=Préparation du modèle local de reconnaissance du texte…
es.PreparingModel=Preparando el modelo local de reconocimiento de texto…
ru.PreparingModel=Подготовка локальной модели распознавания текста…
en.OcrIncomplete=PhotoScan Assist is installed. Text recognition setup was interrupted. Install Ollama if needed and retry recognition in the app.
de.OcrIncomplete=PhotoScan Assist ist installiert. Die Einrichtung der Texterkennung wurde unterbrochen. Installiere bei Bedarf Ollama und starte die Erkennung erneut im Programm.
fr.OcrIncomplete=PhotoScan Assist est installé. La configuration de la reconnaissance a été interrompue. Installez Ollama si nécessaire, puis relancez la reconnaissance dans l’application.
es.OcrIncomplete=PhotoScan Assist está instalado. Se interrumpió la configuración del reconocimiento. Instala Ollama si hace falta y vuelve a iniciar el reconocimiento en la aplicación.
ru.OcrIncomplete=PhotoScan Assist установлен. Настройка распознавания прервана. При необходимости установите Ollama и повторите распознавание в приложении.

[Code]
var
  DownloadPage: TDownloadWizardPage;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(
    CustomMessage('DownloadTitle'), CustomMessage('DownloadSummary'), nil);
end;

function InstallOllama: Boolean;
var
  Code: Integer;
  StageDir, UserSetup: String;
begin
  Result := False;
  DownloadPage.Clear;
  DownloadPage.Add('{#OllamaUrl}', 'OllamaSetup.exe', '{#OllamaHash}');
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
    except
      Log(GetExceptionMessage);
      Exit;
    end;
  finally
    DownloadPage.Hide;
  end;

  WizardForm.StatusLabel.Caption := CustomMessage('InstallingOllama');
  // The original user may not be able to read the elevated setup's temporary folder.
  StageDir := ExpandConstant('{app}\OllamaSetup-') + ExtractFileName(ExpandConstant('{tmp}'));
  if not CreateDir(StageDir) then
  begin
    Log('Ollama setup staging directory could not be created.');
    Exit;
  end;
  UserSetup := StageDir + '\OllamaSetup.exe';
  try
    if not CopyFile(ExpandConstant('{tmp}\OllamaSetup.exe'), UserSetup, True) then
    begin
      Log('Ollama setup could not be copied to the staging directory.');
      Exit;
    end;
    if not ExecAsOriginalUser(UserSetup, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART',
      StageDir, SW_HIDE, ewWaitUntilTerminated, Code) then
    begin
      Log('Ollama setup could not start: ' + SysErrorMessage(Code));
      Exit;
    end;
    Result := Code = 0;
    Log(Format('Ollama setup exit code: %d', [Code]));
  finally
    DeleteFile(UserSetup);
    if not RemoveDir(StageDir) then
      Log('Ollama setup staging directory could not be removed.');
  end;
end;

function PrepareOcr: Boolean;
var
  Exe, Params: String;
  Code, ShowMode: Integer;
begin
  Result := False;
  Exe := ExpandConstant('{app}\{#AppExe}');
  if not ExecAsOriginalUser(Exe, '--check-ollama', ExpandConstant('{app}'),
    SW_HIDE, ewWaitUntilTerminated, Code) then
  begin
    Log('Ollama detection could not start: ' + SysErrorMessage(Code));
    Exit;
  end;
  if Code <> 0 then
  begin
    if not InstallOllama then Exit;
  end
  else Log('Existing Ollama installation found.');

  WizardForm.StatusLabel.Caption := CustomMessage('PreparingModel');
  if WizardSilent then
  begin
    Params := '--prepare-ocr-quiet';
    ShowMode := SW_HIDE;
  end
  else
  begin
    Params := '--prepare-ocr';
    ShowMode := SW_SHOWNORMAL;
  end;
  if not ExecAsOriginalUser(Exe, Params, ExpandConstant('{app}'), ShowMode, ewWaitUntilTerminated, Code) then
  begin
    Log('OCR setup could not start: ' + SysErrorMessage(Code));
    Exit;
  end;
  Result := Code = 0;
  Log(Format('OCR model setup exit code: %d', [Code]));
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep <> ssPostInstall then Exit;
  if not WizardIsTaskSelected('ocr') then Exit;
  if PrepareOcr then Exit;
  Log(CustomMessage('OcrIncomplete'));
  if not WizardSilent then
    MsgBox(CustomMessage('OcrIncomplete'), mbInformation, MB_OK);
end;
