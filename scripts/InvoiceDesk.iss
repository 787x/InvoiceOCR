#define Title "发票整理台 " + Edition
[Setup]
AppId=InvoiceDesk-{#Edition}
AppName={#Title}
AppVersion={#Version}
DefaultDirName={localappdata}\Programs\InvoiceDesk-{#Edition}
DisableDirPage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\InvoiceDesk.exe
OutputBaseFilename=InvoiceDesk-{#Edition}-Setup
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "zh"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\{#Title}"; Filename: "{app}\InvoiceDesk.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\{#Title}"; Filename: "{app}\InvoiceDesk.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\InvoiceDesk.exe"; Description: "{cm:LaunchProgram,{#Title}}"; Flags: postinstall nowait skipifsilent
