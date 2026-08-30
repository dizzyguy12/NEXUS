; ---------------------------------------------------------------------------
;  NEXUS - Windows installer
;
;  Built by BUILD-NEXUS.ps1, which passes the version and the staged publish
;  directory in. Nothing here hard-codes a version, so the installer can never
;  disagree with the binaries it packages.
;
;  Usage:
;    ISCC.exe /DNexusVersion=2.0.0 /DNexusSourceDir=... /DNexusOutputDir=...
;             /DNexusOutputBaseName=NEXUS-2.0.0-Setup NEXUS.iss
; ---------------------------------------------------------------------------

#ifndef NexusVersion
  #error NexusVersion must be provided with /DNexusVersion=x.y.z
#endif

#ifndef NexusSourceDir
  #error NexusSourceDir must be provided with /DNexusSourceDir=<published app folder>
#endif

#ifndef NexusOutputDir
  #define NexusOutputDir "..\..\artifacts"
#endif

#ifndef NexusOutputBaseName
  #define NexusOutputBaseName "NEXUS-" + NexusVersion + "-Setup"
#endif

#ifndef NexusExtrasDir
  #define NexusExtrasDir ""
#endif

#ifndef NexusIconFile
  #define NexusIconFile ""
#endif

#ifndef NexusBrandImage
  #define NexusBrandImage ""
#endif

; NEXUS 2.0 is the release that ships optional local intelligence, so the
; AI component only appears there.
#define NexusIsV20 (Pos("2.", NexusVersion) == 1)

[Setup]
; This GUID identifies NEXUS across every version. Upgrading 1.0 to 1.5 to 2.0
; must replace the installation in place rather than leaving three copies.
AppId={{6E1C7C1F-3A2B-4C55-9F3E-8B1D2A4E7C90}
AppName=NEXUS
AppVersion={#NexusVersion}
AppVerName=NEXUS {#NexusVersion}
VersionInfoVersion={#NexusVersion}
VersionInfoProductVersion={#NexusVersion}
VersionInfoCompany=NEXUS
VersionInfoDescription=NEXUS {#NexusVersion} Setup
AppPublisher=NEXUS
DefaultDirName={autopf}\NEXUS
DefaultGroupName=NEXUS
DisableProgramGroupPage=yes
AllowNoIcons=yes
OutputDir={#NexusOutputDir}
OutputBaseFilename={#NexusOutputBaseName}
#if NexusIconFile != ""
SetupIconFile={#NexusIconFile}
#endif
#if NexusBrandImage != ""
WizardImageFile={#NexusBrandImage}
WizardSmallImageFile={#NexusBrandImage}
WizardKeepAspectRatio=yes
WizardImageBackColor=$00120C08
WizardSmallImageBackColor=$00120C08
#endif
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
WizardSizePercent=110
DisableWelcomePage=no
DisableDirPage=yes
DisableReadyPage=yes
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
MinVersion=10.0.17763
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
UninstallDisplayName=NEXUS {#NexusVersion}
UninstallDisplayIcon={app}\NEXUS.exe
CloseApplications=yes
RestartApplications=no
ShowLanguageDialog=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "explorer"; Description: "Add NEXUS to the &Windows Explorer right-click menu"; GroupDescription: "Windows integration:"
Name: "startup"; Description: "Start NEXUS when I sign in"; GroupDescription: "Windows integration:"; Flags: unchecked

[Types]
Name: "standard"; Description: "Recommended"
Name: "full"; Description: "Everything"
Name: "custom"; Description: "Custom"; Flags: iscustom

[Components]
Name: "app"; Description: "NEXUS Core Search (required)"; Types: standard full custom; Flags: fixed
Name: "tools"; Description: "Web Search support"; Types: standard full custom
Name: "docs"; Description: "Privacy, security and help"; Types: standard full custom
#if NexusIsV20
Name: "ai"; Description: "Local Intelligence support"; Types: standard full custom
#endif

[Files]
Source: "{#NexusSourceDir}\*"; DestDir: "{app}"; Components: app; \
    Flags: ignoreversion recursesubdirs createallsubdirs
#if NexusExtrasDir != ""
Source: "{#NexusExtrasDir}\docs\*"; DestDir: "{app}\docs"; Components: docs; \
    Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#NexusExtrasDir}\tools\*"; DestDir: "{app}\tools"; Components: tools; \
    Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#NexusExtrasDir}\README.md"; DestDir: "{app}"; Components: app; \
    Flags: ignoreversion skipifsourcedoesntexist
Source: "{#NexusExtrasDir}\PRIVACY.md"; DestDir: "{app}"; Components: app; \
    Flags: ignoreversion skipifsourcedoesntexist
Source: "{#NexusExtrasDir}\SECURITY.md"; DestDir: "{app}"; Components: app; \
    Flags: ignoreversion skipifsourcedoesntexist
Source: "{#NexusExtrasDir}\THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Components: app; \
    Flags: ignoreversion skipifsourcedoesntexist
#endif

[Icons]
Name: "{group}\NEXUS"; Filename: "{app}\NEXUS.exe"
Name: "{group}\Uninstall NEXUS"; Filename: "{uninstallexe}"
Name: "{autodesktop}\NEXUS"; Filename: "{app}\NEXUS.exe"; Tasks: desktopicon

[Registry]
; Explorer integration lives under the installing user's own classes so it needs
; no elevation at run time, and every key is removed on uninstall.
Root: HKCU; Subkey: "Software\Classes\Directory\shell\NEXUS.SearchWithNexus"; \
    ValueType: string; ValueName: ""; ValueData: "Search with NEXUS"; \
    Flags: uninsdeletekey; Tasks: explorer
Root: HKCU; Subkey: "Software\Classes\Directory\shell\NEXUS.SearchWithNexus"; \
    ValueType: string; ValueName: "Icon"; ValueData: "{app}\NEXUS.exe"; Tasks: explorer
Root: HKCU; Subkey: "Software\Classes\Directory\shell\NEXUS.SearchWithNexus\command"; \
    ValueType: string; ValueName: ""; ValueData: """{app}\NEXUS.exe"" --search-path ""%1"""; \
    Flags: uninsdeletekey; Tasks: explorer

Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\NEXUS.SearchWithNexus"; \
    ValueType: string; ValueName: ""; ValueData: "Search with NEXUS"; \
    Flags: uninsdeletekey; Tasks: explorer
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\NEXUS.SearchWithNexus"; \
    ValueType: string; ValueName: "Icon"; ValueData: "{app}\NEXUS.exe"; Tasks: explorer
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\NEXUS.SearchWithNexus\command"; \
    ValueType: string; ValueName: ""; ValueData: """{app}\NEXUS.exe"" --search-path ""%V"""; \
    Flags: uninsdeletekey; Tasks: explorer

Root: HKCU; Subkey: "Software\Classes\*\shell\NEXUS.OpenInNexus"; \
    ValueType: string; ValueName: ""; ValueData: "Open in NEXUS"; \
    Flags: uninsdeletekey; Tasks: explorer
Root: HKCU; Subkey: "Software\Classes\*\shell\NEXUS.OpenInNexus"; \
    ValueType: string; ValueName: "Icon"; ValueData: "{app}\NEXUS.exe"; Tasks: explorer
Root: HKCU; Subkey: "Software\Classes\*\shell\NEXUS.OpenInNexus\command"; \
    ValueType: string; ValueName: ""; ValueData: """{app}\NEXUS.exe"" --open-file ""%1"""; \
    Flags: uninsdeletekey; Tasks: explorer

Root: HKCU; Subkey: "Software\Classes\*\shell\NEXUS.FindRelated"; \
    ValueType: string; ValueName: ""; ValueData: "Find related with NEXUS"; \
    Flags: uninsdeletekey; Tasks: explorer
Root: HKCU; Subkey: "Software\Classes\*\shell\NEXUS.FindRelated"; \
    ValueType: string; ValueName: "Icon"; ValueData: "{app}\NEXUS.exe"; Tasks: explorer
Root: HKCU; Subkey: "Software\Classes\*\shell\NEXUS.FindRelated\command"; \
    ValueType: string; ValueName: ""; ValueData: """{app}\NEXUS.exe"" --find-related ""%1"""; \
    Flags: uninsdeletekey; Tasks: explorer

Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: string; ValueName: "NEXUS"; ValueData: """{app}\NEXUS.exe"" --minimized"; \
    Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\NEXUS.exe"; Description: "Launch NEXUS"; \
    Flags: nowait postinstall skipifsilent

[Messages]
ConfirmUninstall=Remove NEXUS from this PC? Your index, settings, saved items and downloaded models are kept in your Windows user profile unless you delete them manually.
StatusExtractFiles=Installing NEXUS...
StatusCreateIcons=Adding shortcuts...
StatusCreateRegistryEntries=Adding Windows integration...
StatusSavingUninstall=Preparing clean uninstall...

[UninstallDelete]
; Only what the installer produced. The user's index, settings, saved
; collections and downloaded models live under %LOCALAPPDATA%\NEXUS and are
; deliberately left in place so reinstalling does not start from nothing.
Type: filesandordirs; Name: "{app}\runtimes"
Type: dirifempty; Name: "{app}"

[Code]
const
  NexusBackground = $00120C08;
  NexusSurface = $001A110B;
  NexusCard = $00231A12;
  NexusText = $00F7F1E6;
  NexusMuted = $00B8A48F;
  NexusAccent = $00FCF6C4;

var
  DownloadPage: TDownloadWizardPage;
  InstallPage: TWizardPage;
  InstallPathEdit: TNewEdit;
  ChangePathButton: TNewButton;
  ExplorerCheck: TNewCheckBox;
  DesktopCheck: TNewCheckBox;
  StartupCheck: TNewCheckBox;
  NeedsDotNet: Boolean;

procedure SetLabelStyle(LabelControl: TNewStaticText; FontSize: Integer;
  Bold: Boolean; ColorValue: TColor);
begin
  LabelControl.Font.Name := 'Segoe UI';
  LabelControl.Font.Size := FontSize;
  LabelControl.Font.Color := ColorValue;
  if Bold then
    LabelControl.Font.Style := [fsBold]
  else
    LabelControl.Font.Style := [];
end;

procedure CreateChoiceCard(TopPos: Integer; const TitleText, BodyText: String;
  CheckBox: TNewCheckBox);
var
  Card: TPanel;
  BodyLabel: TNewStaticText;
begin
  Card := TPanel.Create(InstallPage);
  Card.Parent := InstallPage.Surface;
  Card.Left := ScaleX(8);
  Card.Top := ScaleY(TopPos);
  Card.Width := InstallPage.SurfaceWidth - ScaleX(16);
  Card.Height := ScaleY(62);
  Card.BevelOuter := bvNone;
  Card.Color := NexusCard;

  CheckBox.Parent := Card;
  CheckBox.Left := ScaleX(14);
  CheckBox.Top := ScaleY(10);
  CheckBox.Width := Card.Width - ScaleX(28);
  CheckBox.Height := ScaleY(20);
  CheckBox.Color := NexusCard;
  CheckBox.Caption := TitleText;
  CheckBox.Font.Name := 'Segoe UI Semibold';
  CheckBox.Font.Size := 10;
  CheckBox.Font.Color := NexusText;

  BodyLabel := TNewStaticText.Create(InstallPage);
  BodyLabel.Parent := Card;
  BodyLabel.Left := ScaleX(34);
  BodyLabel.Top := ScaleY(33);
  BodyLabel.Width := Card.Width - ScaleX(48);
  BodyLabel.Height := ScaleY(22);
  BodyLabel.AutoSize := False;
  BodyLabel.WordWrap := True;
  BodyLabel.Caption := BodyText;
  SetLabelStyle(BodyLabel, 8, False, NexusMuted);
end;

procedure ChangeInstallPath(Sender: TObject);
var
  Dir: String;
begin
  Dir := InstallPathEdit.Text;
  if BrowseForFolder('Choose where NEXUS should be installed', Dir, True) then
    InstallPathEdit.Text := Dir;
end;

procedure ApplyNexusWizardStyle();
begin
  WizardForm.Caption := 'NEXUS Setup';
  WizardForm.Color := NexusBackground;
  WizardForm.MainPanel.Color := NexusBackground;
  WizardForm.InnerPage.Color := NexusSurface;

  WizardForm.PageNameLabel.Font.Name := 'Segoe UI Semibold';
  WizardForm.PageNameLabel.Font.Color := NexusText;
  WizardForm.PageDescriptionLabel.Font.Name := 'Segoe UI';
  WizardForm.PageDescriptionLabel.Font.Color := NexusMuted;

  WizardForm.WelcomeLabel1.Caption := 'NEXUS';
  WizardForm.WelcomeLabel1.Font.Name := 'Segoe UI Semibold';
  WizardForm.WelcomeLabel1.Font.Size := 26;
  WizardForm.WelcomeLabel1.Font.Color := NexusAccent;

  WizardForm.WelcomeLabel2.Caption :=
    'Search your files, documents, code, projects and media from one place.' +
    '' + #13#10#13#10 +
    'Core search works locally. Web Search and Local Intelligence are optional ' +
    'and can be set up later inside NEXUS.';
  WizardForm.WelcomeLabel2.Font.Name := 'Segoe UI';
  WizardForm.WelcomeLabel2.Font.Color := NexusMuted;

  WizardForm.FinishedHeadingLabel.Caption := 'NEXUS is ready';
  WizardForm.FinishedHeadingLabel.Font.Name := 'Segoe UI Semibold';
  WizardForm.FinishedHeadingLabel.Font.Color := NexusText;
  WizardForm.FinishedLabel.Caption :=
    'Installation is complete. Launch NEXUS and choose what you want to search.' +
    '' + #13#10#13#10 +
    'Your index, settings, saved items and downloaded models stay in your Windows ' +
    'user profile if you uninstall later.';
  WizardForm.FinishedLabel.Font.Name := 'Segoe UI';
  WizardForm.FinishedLabel.Font.Color := NexusMuted;

  WizardForm.NextButton.Caption := '&Get started';
  WizardForm.NextButton.Font.Name := 'Segoe UI Semibold';
  WizardForm.BackButton.Font.Name := 'Segoe UI';
  WizardForm.CancelButton.Font.Name := 'Segoe UI';
end;

function IsDotNetDesktopInstalled(): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  Rec: TFindRec;
  SharedRoot: String;
begin
  Result := False;

  if RegGetValueNames(HKLM64,
       'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App',
       Names) then
  begin
    for I := 0 to GetArrayLength(Names) - 1 do
    begin
      if Copy(Names[I], 1, 2) = '8.' then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  SharedRoot := ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App');
  if DirExists(SharedRoot) then
  begin
    if FindFirst(SharedRoot + '\8.*', Rec) then
    begin
      try
        Result := True;
      finally
        FindClose(Rec);
      end;
    end;
  end;
end;

function InitializeSetup(): Boolean;
begin
  NeedsDotNet := not IsDotNetDesktopInstalled();
  Result := True;
end;

procedure InitializeWizard();
var
  Hero: TNewStaticText;
  SubHero: TNewStaticText;
  LocationLabel: TNewStaticText;
  OptionalPanel: TPanel;
  OptionalTitle: TNewStaticText;
  OptionalBody: TNewStaticText;
begin
  DownloadPage := CreateDownloadPage(
    'Preparing NEXUS',
    'Downloading the Microsoft .NET Desktop Runtime required by NEXUS.',
    nil);

  ApplyNexusWizardStyle();

  InstallPage := CreateCustomPage(
    wpWelcome,
    'Set up NEXUS',
    'One screen, then install.');

  InstallPage.Surface.Color := NexusSurface;

  Hero := TNewStaticText.Create(InstallPage);
  Hero.Parent := InstallPage.Surface;
  Hero.Left := ScaleX(8);
  Hero.Top := ScaleY(6);
  Hero.Width := InstallPage.SurfaceWidth - ScaleX(16);
  Hero.Height := ScaleY(28);
  Hero.AutoSize := False;
  Hero.Caption := 'Ready in a minute.';
  SetLabelStyle(Hero, 16, True, NexusText);

  SubHero := TNewStaticText.Create(InstallPage);
  SubHero.Parent := InstallPage.Surface;
  SubHero.Left := ScaleX(8);
  SubHero.Top := ScaleY(36);
  SubHero.Width := InstallPage.SurfaceWidth - ScaleX(16);
  SubHero.Height := ScaleY(34);
  SubHero.AutoSize := False;
  SubHero.WordWrap := True;
  SubHero.Caption :=
    'Core Search is included. Choose the Windows integrations you want; ' +
    'everything else can be changed later in Settings.';
  SetLabelStyle(SubHero, 9, False, NexusMuted);

  ExplorerCheck := TNewCheckBox.Create(InstallPage);
  ExplorerCheck.Checked := True;
  CreateChoiceCard(
    78,
    'Explorer integration',
    'Right-click files and folders to search, open or find related items with NEXUS.',
    ExplorerCheck);

  DesktopCheck := TNewCheckBox.Create(InstallPage);
  DesktopCheck.Checked := False;
  CreateChoiceCard(
    146,
    'Desktop shortcut',
    'Add a NEXUS shortcut to the desktop.',
    DesktopCheck);

  StartupCheck := TNewCheckBox.Create(InstallPage);
  StartupCheck.Checked := False;
  CreateChoiceCard(
    214,
    'Start with Windows',
    'Keep NEXUS ready after you sign in. You can change this later.',
    StartupCheck);

  LocationLabel := TNewStaticText.Create(InstallPage);
  LocationLabel.Parent := InstallPage.Surface;
  LocationLabel.Left := ScaleX(8);
  LocationLabel.Top := ScaleY(286);
  LocationLabel.Width := ScaleX(110);
  LocationLabel.Height := ScaleY(18);
  LocationLabel.Caption := 'Install location';
  SetLabelStyle(LocationLabel, 8, True, NexusMuted);

  InstallPathEdit := TNewEdit.Create(InstallPage);
  InstallPathEdit.Parent := InstallPage.Surface;
  InstallPathEdit.Left := ScaleX(8);
  InstallPathEdit.Top := ScaleY(307);
  InstallPathEdit.Width := InstallPage.SurfaceWidth - ScaleX(106);
  InstallPathEdit.Height := ScaleY(24);
  InstallPathEdit.Text := WizardDirValue;
  InstallPathEdit.Font.Name := 'Segoe UI';

  ChangePathButton := TNewButton.Create(InstallPage);
  ChangePathButton.Parent := InstallPage.Surface;
  ChangePathButton.Left := InstallPage.SurfaceWidth - ScaleX(90);
  ChangePathButton.Top := ScaleY(305);
  ChangePathButton.Width := ScaleX(82);
  ChangePathButton.Height := ScaleY(27);
  ChangePathButton.Caption := 'Change...';
  ChangePathButton.OnClick := @ChangeInstallPath;

  OptionalPanel := TPanel.Create(InstallPage);
  OptionalPanel.Parent := InstallPage.Surface;
  OptionalPanel.Left := ScaleX(8);
  OptionalPanel.Top := ScaleY(343);
  OptionalPanel.Width := InstallPage.SurfaceWidth - ScaleX(16);
  OptionalPanel.Height := ScaleY(70);
  OptionalPanel.BevelOuter := bvNone;
  OptionalPanel.Color := NexusBackground;

  OptionalTitle := TNewStaticText.Create(InstallPage);
  OptionalTitle.Parent := OptionalPanel;
  OptionalTitle.Left := ScaleX(12);
  OptionalTitle.Top := ScaleY(9);
  OptionalTitle.Width := OptionalPanel.Width - ScaleX(24);
  OptionalTitle.Height := ScaleY(18);
  OptionalTitle.Caption := 'Optional features stay optional';
  SetLabelStyle(OptionalTitle, 9, True, NexusAccent);

  OptionalBody := TNewStaticText.Create(InstallPage);
  OptionalBody.Parent := OptionalPanel;
  OptionalBody.Left := ScaleX(12);
  OptionalBody.Top := ScaleY(29);
  OptionalBody.Width := OptionalPanel.Width - ScaleX(24);
  OptionalBody.Height := ScaleY(34);
  OptionalBody.AutoSize := False;
  OptionalBody.WordWrap := True;
#if NexusIsV20
  OptionalBody.Caption :=
    'Web Search, Semantic Search, Natural Language Search, Image & Video Search ' +
    'and Speech Search are set up later inside NEXUS. Setup will not silently ' +
    'download multi-gigabyte models.';
#else
  OptionalBody.Caption :=
    'Web Search and other integrations can be configured later inside NEXUS. ' +
    'Setup will not silently download large optional components.';
#endif
  SetLabelStyle(OptionalBody, 8, False, NexusMuted);

  if not WizardSilent then
    WizardSelectTasks('explorer,!desktopicon,!startup');
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result :=
    (PageID = wpSelectDir) or
    (PageID = wpSelectComponents) or
    (PageID = wpSelectProgramGroup) or
    (PageID = wpSelectTasks) or
    (PageID = wpReady);
end;

procedure ApplyInstallChoices();
var
  Tasks: String;
begin
  WizardForm.DirEdit.Text := InstallPathEdit.Text;

  if ExplorerCheck.Checked then
    Tasks := 'explorer'
  else
    Tasks := '!explorer';

  if DesktopCheck.Checked then
    Tasks := Tasks + ',desktopicon'
  else
    Tasks := Tasks + ',!desktopicon';

  if StartupCheck.Checked then
    Tasks := Tasks + ',startup'
  else
    Tasks := Tasks + ',!startup';

  WizardSelectTasks(Tasks);
end;

function DownloadDotNetIfNeeded(): Boolean;
begin
  Result := True;

  if NeedsDotNet and (not WizardSilent) then
  begin
    DownloadPage.Clear;
    DownloadPage.Add(
      'https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe',
      'windowsdesktop-runtime-win-x64.exe',
      '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
      except
        Result := MsgBox(
          'NEXUS needs the Microsoft .NET 8 Desktop Runtime, but Setup could not download it.' +
          '' + #13#10#13#10 +
          'You can install the runtime manually and then launch NEXUS.' +
          '' + #13#10#13#10 +
          'Install NEXUS anyway?',
          mbError, MB_YESNO) = IDYES;
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpWelcome then
    WizardForm.NextButton.Caption := '&Get started'
  else if CurPageID = InstallPage.ID then
    WizardForm.NextButton.Caption := '&Install NEXUS'
  else if CurPageID = wpInstalling then
  begin
    WizardForm.PageNameLabel.Caption := 'Installing NEXUS';
    WizardForm.PageDescriptionLabel.Caption := 'Setting up the app and Windows integration.';
  end
  else if CurPageID = wpFinished then
    WizardForm.NextButton.Caption := '&Done'
  else
    WizardForm.NextButton.Caption := '&Continue';
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;

  if CurPageID = InstallPage.ID then
  begin
    if Trim(InstallPathEdit.Text) = '' then
    begin
      MsgBox('Choose an install location before continuing.', mbError, MB_OK);
      Result := False;
      Exit;
    end;

    ApplyInstallChoices();
    Result := DownloadDotNetIfNeeded();
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
  RuntimeInstaller: String;
begin
  if (CurStep = ssInstall) and NeedsDotNet then
  begin
    RuntimeInstaller := ExpandConstant('{tmp}\windowsdesktop-runtime-win-x64.exe');
    if FileExists(RuntimeInstaller) then
    begin
      Exec(
        RuntimeInstaller,
        '/install /quiet /norestart',
        '',
        SW_SHOW,
        ewWaitUntilTerminated,
        ResultCode);

      if (ResultCode = 0) or (ResultCode = 3010) then
        NeedsDotNet := False;
    end;
  end;
end;

