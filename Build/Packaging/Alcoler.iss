[Setup]
AppId={{A9F726CC-F894-4279-B97B-3EB3111CBD45}
AppName=Alcoler
AppVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\Alcoler
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile={#AppIcon}
UninstallDisplayIcon={app}\Alcoler.exe
CloseApplications=yes
RestartApplications=no
Compression=lzma2
SolidCompression=yes

[Files]
; Keep the bootstrapper first to avoid decompressing the app payload during prerequisite checks.
Source: "{#WebView2Bootstrapper}"; Flags: dontcopy
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Alcoler"; Filename: "{app}\Alcoler.exe"; WorkingDir: "{%USERPROFILE}"

[Messages]
ErrorCloseApplications=Setup could not close all applications automatically. If Alcoler is still running, select Exit from its system tray menu. Close any other applications using the files before continuing.

[Code]
const
  WebView2ClientKey = 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  WebView2BootstrapperName = 'MicrosoftEdgeWebview2Setup.exe';
  WebView2RequiredMessage = 'Alcoler requires the Microsoft Edge WebView2 Runtime. ' +
    'Check your internet connection or install the Evergreen Runtime from Microsoft, then run Setup again.';

function HasWebView2Version(RootKey: Integer): Boolean;
var
  Version: String;
begin
  Result := False;
  if RegQueryStringValue(RootKey, WebView2ClientKey, 'pv', Version) then
  begin
    Version := Trim(Version);
    Result := (Version <> '') and (Version <> '0.0.0.0');
  end;
end;

function HasWebView2Runtime: Boolean;
begin
  Result := HasWebView2Version(HKLM32) or HasWebView2Version(HKCU);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  if HasWebView2Runtime then
    Exit;

  try
    ExtractTemporaryFile(WebView2BootstrapperName);
  except
    Result := WebView2RequiredMessage + #13#10#13#10 +
      'Could not extract the WebView2 bootstrapper: ' + GetExceptionMessage;
    Exit;
  end;

  if not Exec(ExpandConstant('{tmp}\' + WebView2BootstrapperName), '/silent /install',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Result := WebView2RequiredMessage + #13#10#13#10 +
      'Could not start the WebView2 bootstrapper: ' + SysErrorMessage(ResultCode);
    Exit;
  end;

  if not HasWebView2Runtime then
    Result := WebView2RequiredMessage + #13#10#13#10 +
      'Setup could not detect the Runtime after the WebView2 bootstrapper exited (code ' + IntToStr(ResultCode) + ').';
end;
