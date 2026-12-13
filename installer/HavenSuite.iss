; Copyright (C) 2026 Daniel Elliott / Barrer Software. All rights reserved.
; Haven Sovereign Full-Stack AI Suite — All-In-One Windows Installer (Inno Setup 6)
; Bundles:
;   1. haven-server-cs  (End-User Web UI, Image Studio, Admin Panel, RBAC, Discord/MCP/Grid)
;   2. haven-cpp        (Bare-Metal ISO C++20 LLM, Vision, CUDA/TPU & 64-Bit HMB Engine)
;   3. haven-diffusion  (Clean-Room ISO C++20 SD1.5/SDXL/FLUX/HavenBundle + Multi-LoRA Engine)
;
; Build:
;   iscc /DAppVersion=2.0.0 /DStageDir=..\build\suite-stage\win-x64 /DOutDir=..\build\dist installer\HavenSuite.iss

#ifndef AppVersion
  #define AppVersion "2.1.3"
#endif
#ifndef AppFileVersion
  #define AppFileVersion AppVersion
#endif
#ifndef StageDir
  #define StageDir "..\build\suite-stage\win-x64"
#endif
#ifndef OutDir
  #define OutDir "..\build\dist"
#endif

[Setup]
AppId={{8F3B91C4-6D20-4A72-B9A1-2C84E57F2026}
AppName=Haven AI Suite
AppVersion={#AppVersion}
AppVerName=Haven AI Suite {#AppVersion}
AppPublisher=Barrer Software
AppPublisherURL=https://haven.barrersoftware.com
AppSupportURL=https://github.com/ssfdre38/haven-server-cs/issues
AppUpdatesURL=https://github.com/ssfdre38/haven-server-cs/releases
VersionInfoCompany=Barrer Software
VersionInfoDescription=Haven Sovereign Full-Stack AI Suite (haven-server-cs + haven-cpp + haven-diffusion)
VersionInfoCopyright=Copyright (C) 2026 Daniel Elliott / Barrer Software. All rights reserved.
VersionInfoProductName=Haven AI Suite
VersionInfoProductTextVersion={#AppVersion}
VersionInfoVersion={#AppFileVersion}.0
DefaultDirName={autopf}\Haven AI Suite
DefaultGroupName=Haven AI Suite
AllowNoIcons=yes
DisableWelcomePage=no
LicenseFile=INSTALLER_LICENSE.txt
OutputDir={#OutDir}
OutputBaseFilename=HavenSuite-Setup-v{#AppVersion}-win-x64
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
WizardImageFile=wizard-banner.bmp
WizardSmallImageFile=wizard-small.bmp
WizardImageStretch=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
ChangesEnvironment=yes
SetupIconFile=haven-suite.ico
UninstallDisplayIcon={app}\haven-suite.ico

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
BeveledLabel=Barrer Software · haven.barrersoftware.com
WelcomeLabel1=Welcome to Haven AI Suite Setup
WelcomeLabel2=This installs the complete end-to-end Haven Sovereign Local AI Suite {#AppVersion} by Barrer Software in one single installer:%n%n• haven-server-cs — Unified Web UI, Model Hub, Image Studio, AGY CLI, Mesh VPN, Compute Grid, WhatsApp/Discord/Telegram, Voice & Hybrid RAG%n• haven-cpp — Bare-metal ISO C++20 LLM, SigLIP Vision & shared 64-bit HMB Memory Vault%n• haven-diffusion — Clean-room ISO C++20 SD1.5 / SDXL / FLUX / HavenBundle & Multi-LoRA engine%n%nZero Python, zero .NET install required, and 100% of your data, models, and outputs stay yours.

[Types]
Name: "full"; Description: "Full Sovereign AI Suite (Recommended — All 3 Engines)"
Name: "custom"; Description: "Custom Installation (Choose Components)"; Flags: iscustom

[Components]
Name: "core"; Description: "Haven Server CS — Unified Web UI, Image Studio & Control Plane"; Types: full custom; Flags: fixed
Name: "llm"; Description: "Haven C++ Engine (haven-server + haven-cli) — Bare-Metal LLM, Vision & 64-Bit HMB"; Types: full
Name: "diffusion"; Description: "Haven Diffusion Engine (haven-diff-server + haven-diff-cli) — Clean-Room Image/LoRA"; Types: full

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "addtopath"; Description: "Add Haven Suite CLI tools (haven-server-cs, haven-cli, haven-diff-cli) to user PATH"; GroupDescription: "System Integration:"
Name: "firewall"; Description: "Allow Haven AI Studio (Android) LAN access on TCP 18799 (Private networks)"; GroupDescription: "System Integration:"; Check: IsAdminInstallMode

[Dirs]
Name: "{app}"; Permissions: users-modify; Check: IsAdminInstallMode
Name: "{app}\bin"
Name: "{app}\data"
Name: "{app}\data"; Permissions: users-modify; Check: IsAdminInstallMode
Name: "{app}\scripts"
Name: "{%USERPROFILE}\HavenSuite\models\llm"
Name: "{%USERPROFILE}\HavenSuite\models\diffusion"
Name: "{%USERPROFILE}\HavenSuite\models\loras"
Name: "{%USERPROFILE}\HavenSuite\gallery"
Name: "{%USERPROFILE}\HavenSuite\agy-workspace"

[Files]
; Control Plane (haven-server-cs self-contained single-file + native SQLite DLL + web assets)
Source: "{#StageDir}\haven-server-cs.exe"; DestDir: "{app}"; Components: core; Flags: ignoreversion
Source: "{#StageDir}\*.dll"; DestDir: "{app}"; Components: core; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#StageDir}\haven-server-cs.staticwebassets.endpoints.json"; DestDir: "{app}"; Components: core; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#StageDir}\wwwroot\*"; DestDir: "{app}\wwwroot"; Excludes: "uploads\*,*.db,*.db-*,config.json"; Components: core; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\personality\*"; DestDir: "{app}\personality"; Components: core; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\plugins\*"; DestDir: "{app}\plugins"; Components: core; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#StageDir}\appsettings.json.example"; DestDir: "{app}"; Components: core; Flags: ignoreversion
Source: "{#StageDir}\scripts\*"; DestDir: "{app}\scripts"; Components: core; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\Start_Haven_Suite.bat"; DestDir: "{app}"; Components: core; Flags: ignoreversion
Source: "{#StageDir}\Stop_Haven_Suite.bat"; DestDir: "{app}"; Components: core; Flags: ignoreversion
Source: "{#StageDir}\haven-suite.ico"; DestDir: "{app}"; Components: core; Flags: ignoreversion
Source: "{#StageDir}\LICENSE"; DestDir: "{app}"; Components: core; Flags: ignoreversion
Source: "{#StageDir}\COMMERCIAL_LICENSE.md"; DestDir: "{app}"; Components: core; Flags: ignoreversion
Source: "{#StageDir}\RESELL_COMMERCIAL_LICENSE.md"; DestDir: "{app}"; Components: core; Flags: ignoreversion
Source: "{#StageDir}\INSTALLER_LICENSE.txt"; DestDir: "{app}"; Components: core; Flags: ignoreversion

; Shared LLVM-MinGW UCRT Runtime DLLs (needed by haven-cpp & haven-diffusion)
Source: "{#StageDir}\bin\*.dll"; DestDir: "{app}\bin"; Components: llm or diffusion; Flags: ignoreversion skipifsourcedoesntexist

; Haven C++ Engine (LLM + Vision + 64-bit HMB)
Source: "{#StageDir}\bin\haven-server.exe"; DestDir: "{app}\bin"; Components: llm; Flags: ignoreversion
Source: "{#StageDir}\bin\haven-cli.exe"; DestDir: "{app}\bin"; Components: llm; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#StageDir}\bin\wwwroot\*"; DestDir: "{app}\bin\wwwroot"; Components: llm; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist

; Haven Diffusion Engine (Clean-Room SD1.5 / SDXL / FLUX / HavenBundle)
Source: "{#StageDir}\bin\haven-diff-server.exe"; DestDir: "{app}\bin"; Components: diffusion; Flags: ignoreversion
Source: "{#StageDir}\bin\haven-diff-cli.exe"; DestDir: "{app}\bin"; Components: diffusion; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{group}\Launch Haven AI Suite"; Filename: "{app}\Start_Haven_Suite.bat"; WorkingDir: "{app}"; IconFilename: "{app}\haven-suite.ico"; Comment: "Start haven-cpp, haven-diffusion, and haven-server-cs together and open the Haven Web UI"
Name: "{group}\Haven Admin Control Plane"; Filename: "http://127.0.0.1:18799/admin.html"; IconFilename: "{app}\haven-suite.ico"
Name: "{group}\Open Models Folder"; Filename: "{%USERPROFILE}\HavenSuite\models"
Name: "{group}\Stop Haven AI Suite"; Filename: "{app}\Stop_Haven_Suite.bat"; WorkingDir: "{app}"; IconFilename: "{app}\haven-suite.ico"
Name: "{group}\Uninstall Haven AI Suite"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Haven AI Suite"; Filename: "{app}\Start_Haven_Suite.bat"; WorkingDir: "{app}"; IconFilename: "{app}\haven-suite.ico"; Tasks: desktopicon

[Run]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Haven AI Suite (TCP 18799)"""; Flags: runhidden; Tasks: firewall; Check: IsAdminInstallMode
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""Haven AI Suite (TCP 18799)"" dir=in action=allow protocol=TCP localport=18799 profile=private"; Flags: runhidden; Tasks: firewall; Check: IsAdminInstallMode
Filename: "{app}\Start_Haven_Suite.bat"; WorkingDir: "{app}"; Description: "Launch Haven AI Suite now (starts all installed engines & opens Web UI)"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Haven AI Suite (TCP 18799)"""; Flags: runhidden; RunOnceId: "RemoveHavenFirewallRule"; Check: IsAdminInstallMode

[Code]
var
  SuitePage: TInputQueryWizardPage;

procedure AddDirToUserPath(const DirToAdd: string);
var
  OrigPath, CleanDir, NewPath: string;
begin
  CleanDir := RemoveBackslashUnlessRoot(DirToAdd);
  if CleanDir = '' then exit;
  if not RegQueryStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', OrigPath) then
    OrigPath := '';
  if Pos(';' + Uppercase(CleanDir) + ';', ';' + Uppercase(OrigPath) + ';') > 0 then
    exit;
  OrigPath := Trim(OrigPath);
  while (Length(OrigPath) > 0) and (OrigPath[Length(OrigPath)] = ';') do
    Delete(OrigPath, Length(OrigPath), 1);
  if OrigPath = '' then
    NewPath := CleanDir
  else
    NewPath := OrigPath + ';' + CleanDir;
  RegWriteExpandStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', NewPath);
end;

procedure RemoveDirFromUserPath(const DirToRemove: string);
var
  OrigPath, Target, Remaining, Part, NewPath: string;
  P: Integer;
begin
  Target := Uppercase(RemoveBackslashUnlessRoot(DirToRemove));
  if Target = '' then exit;
  if not RegQueryStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', OrigPath) then
    exit;
  Remaining := OrigPath;
  NewPath := '';
  while Remaining <> '' do
  begin
    P := Pos(';', Remaining);
    if P > 0 then
    begin
      Part := Trim(Copy(Remaining, 1, P - 1));
      Delete(Remaining, 1, P);
    end
    else
    begin
      Part := Trim(Remaining);
      Remaining := '';
    end;
    if (Part <> '') and (Uppercase(RemoveBackslashUnlessRoot(Part)) <> Target) then
    begin
      if NewPath = '' then
        NewPath := Part
      else
        NewPath := NewPath + ';' + Part;
    end;
  end;
  if NewPath <> OrigPath then
    RegWriteExpandStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', NewPath);
end;

function JsonEsc(const S: string): string;
begin
  Result := S;
  StringChangeEx(Result, '\', '\\', True);
  StringChangeEx(Result, '"', '\"', True);
end;

procedure StopRunningHavenSuite;
var
  ResultCode: Integer;
begin
  // Gracefully stop running Haven Suite daemons before upgrade/uninstall so files aren't locked
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM haven-server-cs.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM haven-diff-server.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM haven-server.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningHavenSuite;
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    StopRunningHavenSuite;
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    RemoveDirFromUserPath(ExpandConstant('{app}'));
    RemoveDirFromUserPath(ExpandConstant('{app}\bin'));
  end;
end;

procedure InitializeWizard;
begin
  SuitePage := CreateInputQueryPage(
    wpSelectTasks,
    'Haven Suite Folders & Network Settings',
    'Customize bind IP and model directories (defaults work out of the box).',
    'Keep defaults for plug-and-play localhost setup, or point directly to your existing GGUF / Diffusion checkpoints folders.');
  SuitePage.Add('Control Plane Bind IP (127.0.0.1 for local, 0.0.0.0 for LAN/VPN):', False);
  SuitePage.Add('LLM GGUF Models Folder:', False);
  SuitePage.Add('Diffusion Checkpoints Folder:', False);
  SuitePage.Add('LoRAs Folder:', False);
  SuitePage.Values[0] := '127.0.0.1';
  SuitePage.Values[1] := ExpandConstant('{%USERPROFILE}\HavenSuite\models\llm');
  SuitePage.Values[2] := ExpandConstant('{%USERPROFILE}\HavenSuite\models\diffusion');
  SuitePage.Values[3] := ExpandConstant('{%USERPROFILE}\HavenSuite\models\loras');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  CfgPath, CfgJson, ModelsCfgPath, ModelsCfgJson, BindHost, LlmDir, DiffDir, LoraDir, VaultPath: string;
begin
  if CurStep = ssPostInstall then
  begin
    if WizardIsTaskSelected('addtopath') then
    begin
      AddDirToUserPath(ExpandConstant('{app}'));
      AddDirToUserPath(ExpandConstant('{app}\bin'));
    end;

    BindHost  := Trim(SuitePage.Values[0]);
    if BindHost = '' then BindHost := '127.0.0.1';
    LlmDir    := Trim(SuitePage.Values[1]);
    DiffDir   := Trim(SuitePage.Values[2]);
    LoraDir   := Trim(SuitePage.Values[3]);
    VaultPath := ExpandConstant('{app}\data\haven_vault.hmb');

    ForceDirectories(LlmDir);
    ForceDirectories(DiffDir);
    ForceDirectories(LoraDir);

    CfgPath := ExpandConstant('{app}\config.json');
    if not FileExists(CfgPath) then
    begin
      CfgJson :=
        '{' + #13#10 +
        '  "Host": "' + JsonEsc(BindHost) + '",' + #13#10 +
        '  "Port": 18799,' + #13#10 +
        '  "DatabasePath": "data\\haven_server.db",' + #13#10 +
        '  "RequireAuth": true,' + #13#10 +
        '  "AllowRegistration": true,' + #13#10 +
        '  "HavenStack": {' + #13#10 +
        '    "AutoStart": true,' + #13#10 +
        '    "LlmUrl": "http://127.0.0.1:11436",' + #13#10 +
        '    "DiffusionUrl": "http://127.0.0.1:1235",' + #13#10 +
        '    "DiffusionPort": 1235,' + #13#10 +
        '    "HmbVaultPath": "' + JsonEsc(VaultPath) + '",' + #13#10 +
        '    "ModelsDir": "' + JsonEsc(LlmDir) + '",' + #13#10 +
        '    "DiffusionModelsDir": "' + JsonEsc(DiffDir) + '",' + #13#10 +
        '    "DiffusionLorasDir": "' + JsonEsc(LoraDir) + '"' + #13#10 +
        '  }' + #13#10 +
        '}' + #13#10;
      SaveStringToFile(CfgPath, CfgJson, False);
    end;

    // Seed haven-cpp's models_config.json so haven-server.exe immediately discovers the user's LLM folder on first boot
    ModelsCfgPath := ExpandConstant('{app}\bin\models_config.json');
    if DirExists(ExpandConstant('{app}\bin')) and not FileExists(ModelsCfgPath) then
    begin
      ModelsCfgJson :=
        '{' + #13#10 +
        '  "directories": [' + #13#10 +
        '    "' + JsonEsc(LlmDir) + '"' + #13#10 +
        '  ]' + #13#10 +
        '}' + #13#10;
      SaveStringToFile(ModelsCfgPath, ModelsCfgJson, False);
    end;
  end;
end;
