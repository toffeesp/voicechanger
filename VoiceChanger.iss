; Voice Changer — Windows installer (Inno Setup 6)
; Run from the project root:  ISCC.exe VoiceChanger.iss

#define MyAppName "Voice Changer"
#define MyAppVersion "1.2.0"
#define MyAppPublisher "Voice Changer"
#define MyAppExeName "VoiceChanger.exe"
#define MyAppId "{7D3B2A4E-9C1F-4A5B-B7E6-3D8F0C2A91B6}"

[Setup]
AppId={{7D3B2A4E-9C1F-4A5B-B7E6-3D8F0C2A91B6}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; the user must read and accept the GPL text (including its no-warranty /
; no-liability sections) before Setup continues
LicenseFile=LICENSE.txt
; per-user install, no elevation required
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=installer
OutputBaseFilename=VoiceChanger-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
WizardStyle=modern
SetupIconFile=Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
VersionInfoVersion=1.2.0.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=Voice Changer — record and transform your voice in real time
ShowLanguageDialog=no
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional icons:"

[Files]
Source: "publish\win-x64\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
const
  UninstallKey =
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#MyAppId}_is1';

{ Compare dotted version strings numerically, component by component. }
function CompareVersionStrings(const A, B: String): Integer;
var
  PartA, PartB: String;
  Dot, NumA, NumB: Integer;
begin
  Result := 0;
  PartA := A;
  PartB := B;
  repeat
    Dot := Pos('.', PartA);
    if Dot > 0 then
    begin
      NumA := StrToIntDef(Copy(PartA, 1, Dot - 1), 0);
      PartA := Copy(PartA, Dot + 1, Length(PartA));
    end
    else
    begin
      NumA := StrToIntDef(PartA, 0);
      PartA := '';
    end;

    Dot := Pos('.', PartB);
    if Dot > 0 then
    begin
      NumB := StrToIntDef(Copy(PartB, 1, Dot - 1), 0);
      PartB := Copy(PartB, Dot + 1, Length(PartB));
    end
    else
    begin
      NumB := StrToIntDef(PartB, 0);
      PartB := '';
    end;

    if NumA < NumB then
    begin
      Result := -1;
      Exit;
    end;
    if NumA > NumB then
    begin
      Result := 1;
      Exit;
    end;
  until (PartA = '') and (PartB = '');
end;

{ Read DisplayVersion from the uninstall entry of the last installation. }
function GetInstalledVersion(var Version: String): Boolean;
begin
  Result := RegQueryStringValue(HKCU, UninstallKey, 'DisplayVersion', Version);
  if not Result then
    Result := RegQueryStringValue(HKLM, UninstallKey, 'DisplayVersion', Version);
end;

function InitializeSetup(): Boolean;
var
  Installed: String;
  Comparison: Integer;
begin
  Result := True;

  if not GetInstalledVersion(Installed) then
  begin
    Log('No previous Voice Changer installation found.');
    Exit;
  end;

  Comparison := CompareVersionStrings(Installed, '{#MyAppVersion}');
  if Comparison = 0 then
  begin
    Log('Voice Changer ' + Installed + ' is already installed; exiting.');
    SuppressibleMsgBox(
      'Voice Changer ' + Installed + ' is already installed.' + #13#10 + #13#10 +
      'Nothing to do. To repair the installation, uninstall it first and run this setup again.',
      mbInformation, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  if Comparison > 0 then
  begin
    Log('Installed version ' + Installed + ' is newer than {#MyAppVersion}; exiting.');
    SuppressibleMsgBox(
      'A newer version of Voice Changer is already installed (' + Installed + ').' +
      Chr(13) + Chr(10) + Chr(13) + Chr(10) +
      'This setup contains version {#MyAppVersion} and will not downgrade it.',
      mbInformation, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  Log('Upgrading Voice Changer from ' + Installed + ' to {#MyAppVersion}.');
end;
