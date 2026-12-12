# Production installation

```text
Principle -> HTTPS office.massey-smiles.co.nz:443 -> Caddy (on OPENDENTAL)
          -> HTTP 127.0.0.1:5170 -> SMS_Bridge -> JustRemotePhone Call Centre -> phone
```

The bridge runs on OPENDENTAL in MSAdministrator's session, beside Call Centre: the JustRemotePhone
SDK drives Call Centre's desktop, so both need a signed-in session. MSAdministrator signs in
automatically after a restart. Caddy belongs to the admin app
([dental_practice_admin](https://github.com/corrin/dental_practice_admin)), whose install script
sets it up and must run first; the bridge's install adds its own site to it,
`C:\ProgramData\Caddy\sites\sms-bridge.caddy`.

The bridge has no window: a console window clicked into QuickEdit "Select" mode blocks every thread that logs, and closing it kills the bridge. It can't be a Windows service, because a service can't reach Call Centre's desktop. Its output is in `C:\ProgramData\SMS_Bridge\od_logs`. To stop it: `Stop-ScheduledTask 'SMS bridge'; Stop-Process -Name SMS_Bridge`. To start it: `Start-ScheduledTask 'SMS bridge'`.

## Install and upgrade

In an elevated PowerShell on the server, as MSAdministrator:

```powershell
Invoke-WebRequest https://raw.githubusercontent.com/corrin/SMS_Bridge/master/Scripts/install_bridge.ps1 -OutFile $env:TEMP\install_bridge.ps1; Set-ExecutionPolicy Bypass -Scope Process -Force; & $env:TEMP\install_bridge.ps1
```

It installs the latest GitHub release into `C:\Program Files\SMS_Bridge`, serves `office.massey-smiles.co.nz` through Caddy, registers the "SMS
bridge" task that starts it at MSAdministrator's sign-in and restarts it if it stops, and opens
port 5170 to reception only. On the first install it asks for Principle's API key and webhook
signing secret, generates `BRIDGE_API_KEY`, and writes `C:\ProgramData\SMS_Bridge\install-settings.json`
readable only by administrators and MSAdministrator; upgrades keep that file. `-Tag <release>`
installs an earlier release, to roll back. When MSAdministrator is signed in, it starts the bridge
and prints the build and the phone's state.

Before the first install, once, signed in to the server as MSAdministrator by Remote Desktop:

1. Install JustRemotePhone Call Centre, set it to start at sign-in, and pair the practice phone. A
   phone pairs with one Call Centre, so unpair any other first.
2. Sign MSAdministrator in automatically with Sysinternals
   [Autologon](https://learn.microsoft.com/sysinternals/downloads/autologon), which stores the
   password encrypted. MSAdministrator is a local account: the domain must be `OPENDENTAL`. With
   any other domain the sign-in fails silently and Windows resets `AutoAdminLogon` to 0, so the
   bridge stays down after every restart. Lock the screen when done; leave Remote Desktop by
   closing the window, never by Sign out, which stops Call Centre and the bridge.
3. Stop Windows Update restarting the server at will, and restart it weekly instead, so a failed
   automatic sign-in shows up at a known time:
   `Set-ItemProperty 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU' NoAutoRebootWithLoggedOnUsers 1 -Type DWord`
   (not `New-Item -Force`, which empties the existing key), and a SYSTEM scheduled task
   "Weekly maintenance reboot" running `shutdown.exe /r /t 60` on Sundays at 03:00.

On the bridge's first start, Call Centre asks on the console whether to grant SMSBridge access. The window can be hidden (Call Centre is off the taskbar), and until someone ticks "remember answer" and clicks Grant, `phone-status` stays at `Call Centre: Connecting`. The grant is stored as `ServiceClients` in MSAdministrator's Call Centre `user.config`, encrypted per machine, so it cannot be copied from another PC.

## Releasing

A release is built where Call Centre is installed: the bridge compiles against JustRemotePhone's
SDK (`RemotePhoneService.dll`), which releases leave out and the bridge loads from Call Centre's
install at run time. From this repository, after merging to `master`:

```powershell
powershell -ExecutionPolicy Bypass -File Scripts\publish_release.ps1
```

It builds a fresh clone of `master` self-contained for win-x64 and publishes it as a GitHub
release named after the commit. Then run the install command on the server.

## Texts that can't go out

The bridge holds a text while the phone can't send, and sends it once the phone is back: `phone-status` then shows `phone: Unknown`. A failed send is retried after 1, 5, then every 15 minutes. A text the phone never confirms within 10.5 minutes is resent once only, because it may have gone out. Held texts go out only between 08:00 and 20:00 New Zealand time, so a backlog that clears overnight waits for the morning; a text that arrives outside those hours goes straight out if the phone can send it. Principle texts are kept in `C:\ProgramData\SMS_Bridge\msg_guids`, so a restart resumes them.

The phone can also stop confirming while looking healthy: Call Centre stays `Connected`, the phone shows `Idle`, and every text is accepted but never sent (it doesn't appear in Call Centre's SMS list, and the phone shows it "Failed"). The phone normally confirms a text within seconds, so once one has waited 30 seconds the bridge holds the rest and `phone-status` reports `up: false` with `texts: phone accepted texts but confirmed none since <time>`. Every 15 minutes it sends one held text as a test; the first one confirmed releases the rest.

The usual cause is Call Centre half-reconnecting after a network blip. It keeps two connections to the phone app: port 12331 for calls and the call log, and 12321 for texts, send results and phone-state events. Sometimes only 12331 comes back, and calls keep working while texts go nowhere. The bridge checks both connections every 30 seconds. When 12321 has been missing for 2 minutes while 12331 is up, or texts are going unconfirmed, it restarts Call Centre (`CallCentreRestart` in the log). That rebuilds both connections and doesn't drop a call in progress. It restarts at most once every 15 minutes, and at most twice until a restart is seen to work (a text confirmed, or both connections back); after that it logs `CallCentreRestartGaveUp` and `phone-status` says `restarted Call Centre 2 times without fixing it; restart the phone`. A phone that's off or off Wi-Fi has neither connection, so it is never restarted for.

After 4 sending hours (`QueueSettings:GiveUpAfterSendingHours`) the bridge gives up and logs `SendGaveUp`. The bridge marks each Principle message `sent` or `failed` in Principle, and `GET /smsgateway/failed-sms` (with `X-API-Key`) lists the given-up texts until a later text to the same number goes out. dental_practice_admin shows that list to staff, who phone the patient.

Principle offers each text to the bridge once, by webhook, so to catch texts created while it was down, the bridge reads, a minute after startup and every 30 minutes after, the texts of every patient with an appointment from 7 days ago to 30 days ahead, and sends any pending text it hasn't seen (`PrincipleMissedSmsQueued`). Principle has no practice-wide list of texts, so a text to a patient with no appointment in that window, such as a recall, is not caught. A missed text found more than 12 hours after Principle created it (`Principle:MissedSmsMaxAgeHours`) isn't sent, since a late reminder is worse than none; it is marked `failed` in Principle and listed by `failed-sms` (`PrincipleMissedSmsTooOld`). A missed text that is sent gets its 4 sending hours from when the bridge found it, not from when Principle created it.

## SMS warning on reception

Principle doesn't report texts that fail to go out, and the bridge can't report its own crash. So a scheduled task on reception, separate from the bridge, runs `check-sms.ps1` every 5 minutes against the bridge on the server. If `phone-status` answers anything but `"up": true`, it shows reception a warning box. That covers the phone being off or disconnected, Call Centre being closed, the bridge being stopped, crashed or hung, and the server being unreachable. The box asks staff to restart the phone, then ring Corrin.

The box appears on the first failed check. Once dismissed, it reappears at most once an hour while texts still aren't going out, counted from the dismissal. The time of the last dismissal is kept in `%LOCALAPPDATA%\SMS_Bridge\warned-at` on reception, and a good check deletes it, so the next outage warns at once. If that file can't be read or written, the box shows on every check. The task never opens a second box while one is still open.

`phone-status` returns `{"up": bool, "detail": "Call Centre: <state>, phone: <state>"}`, read live from the phone SDK on each request. `up` means Call Centre is connected and can see the phone, the phone is confirming the texts it's given, and no webhook, inbound text or send has been running for more than 5 minutes. A phone `Unknown` for under 3 minutes still counts as up, because it flips to Unknown for moments at a time; texts are held during those moments anyway. A stuck one makes it `false` and adds `, bridge: <operation> stuck <n>s` to `detail`, so a hung bridge warns reception even while the phone is fine.

The release includes the script as `Scripts\check-sms.ps1`. Copy it to reception as `C:\ProgramData\SMS_Bridge\check-sms.ps1`. Then, signed in on reception as the user who will see the box, run this in PowerShell (no elevation needed), with `BRIDGE_API_KEY` from the server's `install-settings.json` and Corrin's number in place of the `<...>` values:

```powershell
$action = New-ScheduledTaskAction -Execute 'conhost.exe' -Argument '--headless powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "C:\ProgramData\SMS_Bridge\check-sms.ps1" -Url "http://192.168.192.30:5170/smsgateway/phone-status" -ApiKey "<BRIDGE_API_KEY>" -CorrinPhone "<number>"'
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 5)
$principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit 0
Register-ScheduledTask -TaskName 'SMS warning' -Action $action -Trigger $trigger -Principal $principal -Settings $settings
```

`conhost.exe --headless` (Windows 11) runs the check with no console window. Launching `powershell.exe -WindowStyle Hidden` directly instead opens a terminal that takes focus for a moment every 5 minutes, which can swallow what reception is typing. Keep the quotes around all three values: a value with spaces otherwise splits into several arguments. With a missing or split value, `-NonInteractive` makes the script fail without showing a box, so acceptance check 5 must see the box appear.

## Principle setup and acceptance checks

Set Principle's webhook URL to `https://office.massey-smiles.co.nz/smsgateway/webhooks/principle`, enable `message.created` events, and use the same signing secret as `Principle.WEBHOOK_SECRET`. The webhook validates `X-Principle-Signature` and `X-Principle-Timestamp`; it does not require the general gateway's `X-API-Key` header.

Principle's built-in SMS must be off. While it is on, Principle sends each outbound message itself (the message shows `practicePhoneNumber: "TNZ"` and turns `sent` within seconds), so with the webhook enabled every patient gets the text twice, and replies to the TNZ number go straight into Principle, bypassing the bridge. With it off, outbound messages show `"Via API"` and stay `pending`.

1. The install prints `gateway-status` and the phone's state; after pairing, `http://localhost:5170/smsgateway/phone-status` with the `X-API-Key` header returns `"up": true`, and so does `http://192.168.192.30:5170/smsgateway/phone-status` from reception. From any other LAN machine, port 5170 on the server should refuse or time out.
2. From outside the office, request `https://office.massey-smiles.co.nz/smsgateway/gateway-status` with `X-API-Key` set to `BRIDGE_API_KEY`. Expect HTTP 200 and the build identity, with a trusted certificate. Without that header, expect 401.
3. Send an SMS from Principle to a controlled test patient/phone, then reply. Verify both directions and the `PrincipleOutboundSmsQueued` and `PrincipleInboundSmsCreated` log events.
4. Restart the server without signing in. Confirm MSAdministrator signs in automatically, Call Centre reconnects to the phone, and the bridge answers.
5. SMS warning, watched from reception: with everything working, no box appears within 5 minutes. Stop the bridge on the server: the box appears within 5 minutes. Dismiss it: no box reappears for an hour. Start the bridge again, wait for one good check, then turn the phone's Wi-Fi off: the box appears within 5 minutes, without waiting out the hour. Turn Wi-Fi back on and check `phone-status` shows `"up": true` again.

Opening the webhook in a browser sends GET; the endpoint requires POST. Test it with a signed Principle event. Debug mode redirects recipients in the general `/send-sms` endpoint, but Principle webhooks queue messages directly: do not rely on debug mode to redirect Principle test messages.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| HTTPS fails or certificate is untrusted | DNS, the router's port forwards, `C:\ProgramData\Caddy\sites\sms-bridge.caddy`, and Caddy on the server (the admin app's install). |
| Caddy returns 502 | The bridge: is MSAdministrator signed in, is the "SMS bridge" task running, and `C:\ProgramData\SMS_Bridge\od_logs`. |
| The bridge won't start | `od_logs`; "Install JustRemotePhone Call Centre" means its SDK is missing from `C:\Program Files (x86)\JustPhone\CallCenter\SDK\bin`. |
| Webhook returns 401 or invalid-signature 400 | Matching signing secret and Principle's signature/timestamp headers. |
| `phone-status` stuck at `Call Centre: Connecting` | Call Centre's access prompt for SMSBridge is waiting on the console (see Install and upgrade). |
| `phone-status` detail ends `bridge: … stuck <n>s` | The bridge is hung on that operation. Note the detail and the last lines of `od_logs`, then restart it: `Stop-ScheduledTask 'SMS bridge'; Stop-Process -Name SMS_Bridge; Start-ScheduledTask 'SMS bridge'`. |
| Patients get each text twice | Principle's built-in SMS is still on. |
| Gateway works but SMS fails | Call Centre, phone pairing, and the phone's connection (`phone-status`). |
| `phone-status` detail ends `texts: phone accepted texts but confirmed none since …`; log shows `SendingHeld` and `SendingTest` | Call Centre takes texts but doesn't send them. The bridge restarts Call Centre itself; if the detail says it restarted twice without fixing it, restart the JustRemotePhone app on the phone, or the phone, then re-pair it with Call Centre. Held texts go out once a test text is confirmed. |
| `phone-status` detail shows `phone: Unknown`; log shows `SendingHeld` | Call Centre can't reach the phone, so texts are held. Restart the phone or its Wi-Fi; held texts go out within seconds of `SendingResumed`. |

[Scripts/collect-evidence.ps1](Scripts/collect-evidence.ps1) includes Caddy process/configuration discovery and bridge diagnostics. Adjust its historical log-date filters for a new incident. Its output can include patient information.
