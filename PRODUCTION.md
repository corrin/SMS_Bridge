# SMS Gateway production runbook

OPENDENTAL runs the SMS_Bridge Windows service under LocalService. Caddy accepts HTTPS on office.massey-smiles.co.nz and forwards to localhost port 5170. The handset runs [SMS Gateway for Android](https://docs.sms-gate.app/installation/) in local server mode. No Windows sign-in is required.

## After a restart

The Windows service starts automatically. Leave the desktop task disabled in gateway mode. On the phone, unlock once after a reboot and check Wi-Fi and mobile service. SMSGate uses Android's normal boot event, which can wait for the first unlock. Keep the PIN and screen lock. Confirm that the local service starts by itself, a fresh signed ping reaches the bridge and the next hourly SMS arrives. Check the handset inbox for replies around any outage.

Check **Text check** in Dental Practice Admin. A failed check calls for checking both directions and the sending phone's automation. A passing check does not prove a patient received a text or that a reply reached Principle.

## Emergency return to Call Centre

1. Pause reminders. Let current sends finish. Resolve uncertain sends against the phone before switching and keep the live message store in place. Pause the hourly test sender while using the desktop bridge.
2. On the handset open **Remote Phone** and turn on **Service status**. Leave the pairing intact. Enable **Autostart** if staying on Call Centre. Keep SMSGate reachable until the switch removes its webhooks.
3. Sign in as MSAdministrator. The desktop bridge launches Call Centre through its SDK. In elevated Windows PowerShell run the following.

```powershell
Set-Location 'C:\Program Files\SMS_Bridge_Switch'
.\Switch-Sms.ps1 CallCentre
```

4. Verify the connected phone status and a controlled round trip. Stop SMSGate and turn off its Start on boot. If webhook removal failed, check the handset for outstanding deliveries and remove the two bridge webhooks before reactivation. Reconcile replies across the switch. Both modes need a working handset.

The disabled desktop task and desktop installation are the fast recovery path. The admin-only `CallCentre-38e8f85` folder beside the switch contains a verified copy of the binaries, a SHA-256 manifest, the task XML and the old login entry. Use these only if the working installation is damaged. Keep current live configuration, queue and deduplication files. Restoring stale queue files risks duplicate texts.

## Switch between the two installations

On OPENDENTAL keep [Switch-Sms.ps1](Scripts/Switch-Sms.ps1) in an administrator-controlled directory. Run from that directory in elevated Windows PowerShell. For the desktop option sign in as MSAdministrator and keep Call Centre paired.

```powershell
.\Switch-Sms.ps1 Gateway
.\Switch-Sms.ps1 CallCentre
.\Switch-Sms.ps1 Status
```

Run **one** command for the desired mode. Status reports the active host only. The first Gateway run downloads the pinned, checksum-verified Windows build, prompts for the phone URL, username, password and webhook signing key, and saves them in an ACL-restricted file. Subsequent switches reuse both installations. The switch manages both gateway webhooks, disables the inactive host and checks phone status. It attempts to restore the previous host on failure when the queue permits.

For Gateway, start the local server and enable Start on boot before switching. Once verified, exit Call Centre, leave its independent Windows startup entry disabled, and turn off both Autostart and Service status in Remote Phone. Retain the disabled desktop task and pairing. Resume the hourly sender and verify a fresh heartbeat.

Before switching, pause reminders, let the queue drain and check for unconfirmed messages. The script checks the persisted Principle queue. Direct API sends live in memory and must finish first. Check for replies around the switch and verify a controlled round trip afterwards. If the phone API is offline during rollback, stop the Android gateway and clear its webhook and outstanding retries before reactivation. Do not assume cross-provider deduplication.

## One-time handset setup

1. Schedule a quiet period. Pause new reminders, drain pending and unconfirmed sends, and check the handset against Principle. Keep the existing desktop install, pairing and scheduled task for rollback. Record the installed build from `/smsgateway/gateway-status` and back up the settings securely.
2. Install the standard APK. Enable Local Server only, SMS send/receive permissions and Start on boot. Set SMSGate battery use to Unrestricted, disable automatic permission removal, and keep it out of sleeping and deep sleeping apps. Enable alerts and hide notification content on the lock screen. Reserve the current Wi-Fi MAC address in DHCP. Keep the API private. Version 1.79.6 serves HTTP on port 8080. Wi-Fi encryption alone leaves Basic credentials and SMS content unencrypted on the wired LAN. Prefer a protected link and never forward the phone port to the internet.
3. Set a strong webhook signing key on the phone and enable automatic time on both hosts. Set [Settings → Ping](https://docs.sms-gate.app/features/ping/) to **300 seconds**. The switch script manages both `sms:received` and `system:ping` at the same callback. Disable RCS on this dedicated SMS handset. Keep the phone local API available for the installer's preflight.
4. Preserve `C:\ProgramData\SMS_Bridge\install-settings.json` with the existing Principle and bridge keys. The switch script writes the following structure to a separate admin-only `C:\ProgramData\SMS_Bridge\smsgate.json`, replacing the examples with the local server credentials and the same signing key.

```json
{
  "SmsSettings": { "Provider": "SmsGate" },
  "Providers": {
    "SmsGate": {
      "Url": "https://phone.example.invalid/",
      "Username": "<local username>",
      "Password": "<local password>",
      "SigningKey": "<webhook signing key>"
    }
  }
}
```

## Heartbeat setup

The switch script installs a pinned build on first use. The installer adds the ping webhook alongside the existing incoming SMS webhook on service upgrades. Copy the release's warning script to reception. Call Centre operates independently of both heartbeat checks.

On the sending phone, schedule one ordinary SMS containing only `SMS-BRIDGE-HEARTBEAT` to the practice number every hour on the hour from 7am through 4pm daily, New Zealand time. Use one sender at a time so a second automation cannot mask a failure. The bridge accepts the marker from any number, ignoring capitalisation and surrounding whitespace. It never sends a test text or forwards the marker to Principle.

Set up the sending automation before rollout. Verify that the phone sends while locked, that the practice handset receives an SMS, and that `/smsgateway/phone-status` shows both a recent ping and the SMS heartbeat time. Any valid incoming SMS counts, including a patient reply. Only the exact marker is consumed. If the iPhone misses one send the next hourly message can still arrive without a warning. A successful heartbeat cannot verify a write to Principle.

## Maintainer release and manual installation

After merging to master run `Scripts\publish_release.ps1` on the build machine. It publishes a self-contained win-x64 release from a fresh clone of master. Use the matching installer on OPENDENTAL in elevated PowerShell. The admin app's Caddy must already serve the sites directory.

```powershell
Disable-ScheduledTask -TaskName 'SMS bridge'
Stop-ScheduledTask -TaskName 'SMS bridge'
# Register the phone webhook here.
.\Scripts\install_bridge.ps1 -Tag <release-tag>
```

The installer leaves the desktop files in place, installs into `C:\Program Files\SMS_Bridge_Service` and starts service `SMS_Bridge`. On service upgrades run only the installer. Logs are under `C:\ProgramData\SMS_Bridge\od_logs`. Check the acceptance tests below before resuming reminders.

## Manual recovery if the switch script cannot start Call Centre

[Desktop source and installer at 11257c2](https://github.com/corrin/SMS_Bridge/tree/rollback/call-centre-11257c2). The installed desktop build is the first choice for rollback.

1. Pause reminders. Let queued sends finish. Check SMS Gateway history, the phone's sent folder, received replies and Principle for missed or uncertain messages. A desktop restart can resend an awaiting message. Resolve any uncertain sends before starting the desktop bridge. Leave the current `msg_guids` store in place. Restoring an old snapshot can replay sends.
2. In elevated PowerShell disable and stop the service if present. Remove both SMS Gateway webhooks, stop the phone gateway and disable its autostart. Ensure no gateway messages are still queued on the handset.

```powershell
if (Get-Service SMS_Bridge -ErrorAction SilentlyContinue) {
    Set-Service SMS_Bridge -StartupType Disabled
    Stop-Service SMS_Bridge
}
Get-Process SMS_Bridge -ErrorAction SilentlyContinue
```

3. With no bridge process running, start Remote Phone on the handset, sign in as MSAdministrator, reconnect Call Centre and run the following. If the task is missing, restore the exported task from the archive or use the desktop installer from the rollback branch with the **original desktop release tag**, never the latest release.

```powershell
Enable-ScheduledTask -TaskName 'SMS bridge'
Start-ScheduledTask -TaskName 'SMS bridge'
```

4. Verify phone status and a controlled round trip. Reconcile messages during the gap manually. The two providers do not share receipt identifiers. Restore desktop sign-in arrangements if needed for unattended reboots.

## Delivery behaviour

The bridge polls the phone by attempt ID after submission and after service restart. Confirmed failures retry after 1, 5, then 15 minutes until the sending-hours deadline. Unresolved submissions are marked failed for manual checking after 15 minutes. Never resend an uncertain message without checking the handset. A sent status confirms dispatch rather than receipt by the patient.

Incoming webhooks use HMAC-SHA256 over the raw body followed by the timestamp, with a five-minute clock tolerance. Receipt IDs suppress webhook retries even after deletion from the local inbox. Review `PrincipleInboundSmsFailed` and `PrincipleInboundSmsUnmatched` against the phone inbox. A saved reply does not guarantee a successful write to Principle.

## SMS warning on reception

The separate reception task, when installed, runs `check-sms.ps1` every 5 minutes against the bridge on the server. If `phone-status` answers anything but `"up": true`, it shows reception a warning box. That covers the phone being off or disconnected, SMS Gateway being stopped, the bridge being stopped, crashed or hung, and the server being unreachable. After a restart staff must unlock the handset once.

The box appears on the first failed check. Once dismissed, it reappears at most once an hour while texts still aren't going out, counted from the dismissal. The time of the last dismissal is kept in `%LOCALAPPDATA%\SMS_Bridge\warned-at` on reception, and a good check deletes it, so the next outage warns at once. If that file can't be read or written, the box shows on every check. The task never opens a second box while one is still open.

Phone status checks both webhook registrations, outstanding confirmations and stuck bridge operations. Ten minutes without a signed ping, including after startup, raises a fault. From 7am until 5pm NZ time the bridge checks for any inbound SMS across two consecutive hourly tests. At 8:05am it looks for an SMS since 7am. At 9:05am it looks for one since 8am, and so on. It uses the phone's receipt time so a retried webhook cannot make an old SMS look new. A fresh SMS clears the fault. Only scheduled hours since service startup count. If both checks are missed, check the sending phone and text the marker manually before assuming an outage. The warning appears on reception's next check while signed in.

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

1. The install prints `gateway-status` and the phone's state; after registration, `http://localhost:5170/smsgateway/phone-status` with the `X-API-Key` header returns `"up": true`, and so does `http://192.168.192.30:5170/smsgateway/phone-status` from reception. From any other LAN machine, port 5170 on the server should refuse or time out.
2. From outside the office, request `https://office.massey-smiles.co.nz/smsgateway/gateway-status` with `X-API-Key` set to `BRIDGE_API_KEY`. Expect HTTP 200 and the build identity, with a trusted certificate. Without that header, expect 401.
3. Send an SMS from Principle to a controlled test patient/phone, then reply. Verify both directions and the `PrincipleOutboundSmsQueued` and `PrincipleInboundSmsCreated` log events.
4. Restart the server without signing in. Restart the handset, interrupt Wi-Fi, then restore it. Repeat a controlled round trip and verify one copy each way.
5. SMS warning, watched from reception: with everything working, no box appears within 5 minutes. Stop the bridge on the server: the box appears within 5 minutes. Dismiss it: no box reappears for an hour. Start the bridge again, wait for one good check, then turn the phone's Wi-Fi off: the box appears within 5 minutes, without waiting out the hour. Turn Wi-Fi back on and check `phone-status` shows `"up": true` again.

Opening the webhook in a browser sends GET; the endpoint requires POST. Test it with a signed Principle event. Debug mode redirects recipients in the general `/send-sms` endpoint, but Principle webhooks queue messages directly: do not rely on debug mode to redirect Principle test messages.
