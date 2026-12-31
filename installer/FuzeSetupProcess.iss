{ Shared by Fuze and Fuze Lite. Keep the original handle through consent and shutdown. }
const
  QueryProcessAndWait = $00101000; { SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION }
  QueryWaitAndTerminate = $00101001;
  OwnerWindow = 4; { GW_OWNER }
  CloseWindowMessage = $0010; { WM_CLOSE }
  WaitSignaled = 0;
  WaitTimedOut = 258;
  ForceCloseTimeout = 5000;

var
  SetupPlayerExpectedImage, SetupPlayerImage, SetupPlayerProduct: String;
  SetupPlayerWindow: HWND;
  SetupPlayerProcess: THandle;
  SetupPlayerProcessId: DWORD;
  SetupPlayerFindOtherCopy, SetupPlayerAmbiguous: Boolean;

{ These installers use the 32-bit Inno Setup engine even in 64-bit install mode. }
function EnumWindows(Callback: LongWord; Data: LongInt): LongInt;
  external 'EnumWindows@user32.dll stdcall';
function GetWindow(Window: HWND; Command: UINT): HWND;
  external 'GetWindow@user32.dll stdcall';
function IsWindowVisible(Window: HWND): LongInt;
  external 'IsWindowVisible@user32.dll stdcall';
function IsWindowEnabled(Window: HWND): LongInt;
  external 'IsWindowEnabled@user32.dll stdcall';
function GetWindowThreadProcessId(Window: HWND; var ProcessId: DWORD): DWORD;
  external 'GetWindowThreadProcessId@user32.dll stdcall';
function OpenProcess(Access: DWORD; InheritHandle: LongInt; ProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function QueryFullProcessImageNameW(Process: THandle; Flags: DWORD; Buffer: String; var Size: DWORD): LongInt;
  external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): LongInt;
  external 'CloseHandle@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function TerminateProcess(Process: THandle; ExitCode: UINT): LongInt;
  external 'TerminateProcess@kernel32.dll stdcall';

procedure ReleaseSetupPlayer;
begin
  if SetupPlayerProcess <> 0 then CloseHandle(SetupPlayerProcess);
  SetupPlayerProcess := 0;
  SetupPlayerProcessId := 0;
  SetupPlayerWindow := 0;
  SetupPlayerImage := '';
end;

function IsOtherSetupPlayerImage(ImagePath: String): Boolean;
var Shell, Folder, Item: Variant;
begin
  Result := False;
  if CompareText(ExtractFileName(ImagePath), ExtractFileName(SetupPlayerExpectedImage)) <> 0 then Exit;
  try
    Shell := CreateOleObject('Shell.Application');
    Folder := Shell.NameSpace(ExtractFileDir(ImagePath));
    Item := Folder.ParseName(ExtractFileName(ImagePath));
    Result := (CompareText(Item.ExtendedProperty('System.Software.ProductName'), SetupPlayerProduct) = 0) and
      (CompareText(Item.ExtendedProperty('System.OriginalFileName'),
        ChangeFileExt(ExtractFileName(SetupPlayerExpectedImage), '.dll')) = 0);
  except
    Log('Setup could not verify the identity of a player outside the install folder.');
  end;
end;

function FindSetupPlayerWindow(Window: HWND; Data: LongInt): LongInt;
var Candidate: THandle; ProcessId, ImageLength: DWORD; ImagePath: String;
begin
  Result := 1;
  { Keep disabled owner windows for settings dialogs. Only visible windows
    are eligible outside the exact, managed installation path. }
  if (GetWindow(Window, OwnerWindow) <> 0) or
     ((Data = 0) and (IsWindowVisible(Window) = 0)) then Exit;
  if GetWindowThreadProcessId(Window, ProcessId) = 0 then Exit;
  if ProcessId = SetupPlayerProcessId then Exit;
  Candidate := OpenProcess(QueryWaitAndTerminate, 0, ProcessId);
  if Candidate = 0 then Candidate := OpenProcess(QueryProcessAndWait, 0, ProcessId);
  if Candidate = 0 then Exit;
  try
    ImageLength := 32768;
    SetLength(ImagePath, ImageLength);
    if QueryFullProcessImageNameW(Candidate, 0, ImagePath, ImageLength) = 0 then Exit;
    SetLength(ImagePath, ImageLength);
    if SetupPlayerFindOtherCopy then
    begin
      if not IsOtherSetupPlayerImage(ImagePath) then Exit;
      if SetupPlayerProcess <> 0 then
      begin
        SetupPlayerAmbiguous := True;
        Result := 0;
        Exit;
      end;
    end
    else if CompareText(ImagePath, SetupPlayerExpectedImage) <> 0 then Exit;
    SetupPlayerWindow := Window;
    SetupPlayerProcessId := ProcessId;
    SetupPlayerProcess := Candidate;
    SetupPlayerImage := ImagePath;
    Candidate := 0;
    if not SetupPlayerFindOtherCopy then Result := 0;
  finally
    if Candidate <> 0 then CloseHandle(Candidate);
  end;
end;

function FindSetupPlayer(InstalledImage, ProductName: String; AllowOtherCopy: Boolean): Boolean;
begin
  ReleaseSetupPlayer;
  SetupPlayerExpectedImage := InstalledImage;
  SetupPlayerProduct := ProductName;
  SetupPlayerAmbiguous := False;
  SetupPlayerFindOtherCopy := False;
  EnumWindows(CreateCallback(@FindSetupPlayerWindow), 0);
  if SetupPlayerProcess = 0 then EnumWindows(CreateCallback(@FindSetupPlayerWindow), 1);
  if (SetupPlayerProcess = 0) and AllowOtherCopy then
  begin
    SetupPlayerFindOtherCopy := True;
    EnumWindows(CreateCallback(@FindSetupPlayerWindow), 0);
  end;
  if SetupPlayerAmbiguous then ReleaseSetupPlayer;
  Result := SetupPlayerProcess <> 0;
  if Result then Log('Identified player process for the installer: ' + SetupPlayerImage)
  else Log('No uniquely identified player process; setup will not terminate anything.');
end;

function IsSetupPlayerWindow(Window: HWND): Boolean;
var ProcessId: DWORD;
begin
  Result := (Window <> 0) and (GetWindowThreadProcessId(Window, ProcessId) <> 0) and
    (ProcessId = SetupPlayerProcessId);
end;

function ForceSetupPlayerClose: Boolean;
var State: DWORD;
begin
  Result := False;
  if SetupPlayerProcess = 0 then Exit;
  State := WaitForSingleObject(SetupPlayerProcess, 0);
  Result := State = WaitSignaled;
  if State <> WaitTimedOut then Exit;
  Log('Normal close did not finish. Using the previously approved forced close: ' + SetupPlayerImage);
  if TerminateProcess(SetupPlayerProcess, 1) = 0 then
  begin
    Log('Windows did not allow forced termination of the identified player.');
    Result := WaitForSingleObject(SetupPlayerProcess, 0) = WaitSignaled;
    Exit;
  end;
  Result := WaitForSingleObject(SetupPlayerProcess, ForceCloseTimeout) = WaitSignaled;
  if not Result then Log('The player did not exit after the forced close.');
end;
