# Tally WhatsApp Sender (TallyPrime 2.1 · Windows 11)

Send a **Sales or POS invoice as a PDF** to the party's **mobile number** on
WhatsApp, directly from Tally.

When you save a voucher, Tally reads the party's mobile number from the ledger.
If the party has one, Tally asks whether to send the invoice on WhatsApp. If you
say yes, it exports the voucher to PDF and hands it to a small WhatsApp service
running on the same PC, which sends the file. Parties **without** a mobile
number are skipped silently: no prompt, no export.

Originally based on
[`tejavarma-aln/TallyWhatsappSender`](https://github.com/tejavarma-aln/TallyWhatsappSender).

---

## How it works

```
 ┌─────────────┐   On: Form Accept   ┌───────────────────────────────────────┐
 │ TallyPrime  │ ──────────────────► │ TDL: WA_SendInvoiceOnWhatsApp         │
 │ Sales Color │                     │  1. $LedgerMobile -> phone number     │
 └─────────────┘                     │     (no number? stop, no prompt)      │
                                     │  2. Query Box  (send on WhatsApp?)    │
                                     │  3. EXPORT REPORT  -> PDF             │
                                     │  4. EXEC COM INTERFACE WhatsAppEngine │
                                     └───────────────┬───────────────────────┘
                                                     │ COM
                                                     ▼
                                     ┌───────────────────────────────────────┐
                                     │ TallyWhatsappSender.dll  (C#)         │
                                     │  checks numbers + PDF, archives copy  │
                                     └───────────────┬───────────────────────┘
                                                     │ POST http://127.0.0.1:9340/send
                                                     ▼
                                     ┌───────────────────────────────────────┐
                                     │ Windows service "TallyWhatsApp"       │
                                     │  node service\server.js               │
                                     │  whatsapp-web.js -> PDF + caption     │
                                     └───────────────────────────────────────┘
```

* Tally's TDL cannot start programs or attach files, so it calls a **COM DLL**
  (`[COM Interface: ...]` + `EXEC COM INTERFACE`).
* The DLL copies the PDF, returns to Tally, and posts the job to the **WhatsApp
  service** in the background. It shows a message box only when a send fails.
  It never retries.
* The service is a Node.js app built on
  [`whatsapp-web.js`](https://github.com/pedroslopez/whatsapp-web.js). It keeps
  WhatsApp linked all the time, so a send takes a few seconds and no browser
  window opens. It is registered as a Windows service with
  [WinSW](https://github.com/winsw/winsw): it starts at boot and is restarted
  automatically if it crashes.
* The service listens on `127.0.0.1` only and answers only requests addressed to
  `127.0.0.1` or `localhost`, so other machines and web pages cannot use it.

---

## Repository layout

| Path | Purpose |
| --- | --- |
| `TDL/WhatsAppSender.tdl` | The Tally TDL: form hook, PDF export, COM call, settings. |
| `src/TallyWhatsappSender/WhatsAppSender.cs` | The COM class: numbers, PDF path, archive, log, call to the service. |
| `service/server.js` | The WhatsApp service (express + whatsapp-web.js). |
| `service/test/` | Tests for the service (`npm test`). |
| `scripts/install.ps1` | Installs everything: Node.js, the service, the DLL, the TDL, the QR login. |
| `scripts/uninstall.ps1` | Removes the service, the DLL and the TDL (keeps the WhatsApp login). |
| `scripts/selftest.ps1` | Sends a PDF through the installed COM object, without Tally. |
| `scripts/build.ps1` | Builds the DLL locally (only needed if you do not use the release zip). |
| `.github/workflows/build.yml` | Builds the DLL, tests the service and publishes the release zip. |

---

## Requirements

* **Windows 11**
* **TallyPrime 2.1** or later (32-bit or 64-bit; the add-on handles both)
* **.NET Framework 4.8** (already present on Windows 11)
* Internet access. The installer gets **Node.js LTS** and **Google Chrome** with
  `winget` if they are missing (works with Node.js 18 up to 26). The service
  uses the installed Chrome; npm does not download another copy.

---

## Build

GitHub Actions builds the DLL on every push. Tag a version to publish a release:

```bash
git tag v1.2.1 && git push origin v1.2.1
```

The release has `TallyWhatsAppSender.zip`, which holds the built DLL, the TDL,
the service and the scripts. The shop PC needs no .NET SDK.

To build locally instead, install the [.NET SDK](https://dotnet.microsoft.com/download) and run:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
```

---

## Install

1. Download `TallyWhatsAppSender.zip` from the latest GitHub release and unzip it.
2. Close TallyPrime.
3. In the unzipped folder, run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1
   ```

The script asks for Administrator rights (UAC) by itself. It will:

1. install **Node.js LTS** with `winget` if `node.exe` is not found,
2. install **Google Chrome** with `winget` if it is not found,
3. copy the service to `C:\ProgramData\TallyWhatsAppSender\app`, run
   `npm install` there, and register the **`TallyWhatsApp`** Windows service (WinSW, pinned
   by SHA-256). The service starts at boot and restarts 10 seconds after a crash,
4. remove files left by the old Selenium versions from the Tally folder,
5. copy `TallyWhatsappSender.dll` next to `Tally.exe` (`-TallyDir`), register
   it with **both** the 32-bit and 64-bit `regasm /codebase`, and check that the
   COM object can be created,
6. copy the TDL (`-TdlDir`) and create the PDF folder (`-OutputDir`),
7. open **http://127.0.0.1:9340/** in your browser and wait up to 5 minutes for
   you to scan the QR code: **WhatsApp → Settings → Linked devices → Link a
   device**. Add `-SkipLogin` to do this later.

> `regasm` prints the warning `RA0000` because the assembly is unsigned. That is
> expected.

Running the installer again is quick: steps that are already done (Node.js,
Chrome, npm packages, the service, the DLL registration) are skipped, and the
WhatsApp link is kept. Add `-Force` to redo every step.

### Link WhatsApp later, or again

Open **http://127.0.0.1:9340/** on the Tally PC. It shows the QR code when
WhatsApp is not linked, and "WhatsApp is linked" when it is. The link is stored
in `C:\ProgramData\TallyWhatsAppSender\wwebjs-auth` and survives restarts.

### Load the TDL in Tally

1. Press **F1** (Help) → **TDLs & Add-Ons** → **F4** (Manage Local TDLs).
2. Set **Load selected TDL files on startup** to **Yes**.
3. Enter the path to `C:\Users\Admin\OneDrive\TDL\WhatsAppSender.tdl` and accept.
4. **Restart TallyPrime** so it picks up the COM registration.

---

## Usage

1. Create a **Sales** or **POS** voucher.
2. Make sure the party ledger has the mobile number:
   *Ledger → F12 → Provide Contact Details = Yes → **Mobile No.***
   Enter a **10-digit** number; `91` is added automatically. You may put several
   comma-separated numbers to send to more than one contact.
3. Save the voucher (**Ctrl+A**). If the party has a mobile number, Tally asks
   *"Send this invoice on WhatsApp?"*. Parties without one, like Cash or
   "Not Applicable" on a POS sale, are skipped silently.
4. Tally exports the PDF, then you can carry on working while it is sent.
   Nothing pops up when it succeeds. If it fails, a message box shows the
   mobile number and the error, for example `WhatsApp is not logged in on this PC`,
   `919876543210 is not on WhatsApp`, or
   `the WhatsApp service on this PC is not answering`.

Every result, including `Success: ...`, is written to
`%LOCALAPPDATA%\TallyWhatsAppSender\log.txt`. If you close Tally during a send,
the service still finishes it, but the result is only in the service log.

A send counts as done only when WhatsApp's server confirms it got the message.

The PDF is written to `WAFolder\WhatsApp_Invoice.pdf`. The DLL copies it to a
dated folder in `WAFolder\sent\` and sends that copy, so saving the next invoice
cannot change a send in progress.

> **POS invoices:** the hook is on the `Sales Color` form, which POS vouchers
> (Sales class, "Use for POS invoicing" = Yes) are expected to use as well. This
> has not been checked on a real POS screen yet. If saving a POS invoice for a
> party with a mobile number shows no WhatsApp prompt, POS uses another form:
> add the same `On : Form Accept` line to that form in the TDL.

---

## Test without Tally

`scripts/selftest.ps1` calls the installed COM object directly:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\selftest.ps1 -Number 9876543210
powershell -ExecutionPolicy Bypass -File .\scripts\selftest.ps1 -Number 9876543210 -Pdf C:\path\invoice.pdf
```

It prints the result and the last 30 lines of the DLL log. Without `-Pdf` it
picks the newest PDF in `OneDrive\Export`, the Desktop, Downloads or Documents.

The service has its own tests:

```bash
cd service && npm install && npm test
```

---

## Configuration

The `[System: Formulae]` block at the bottom of `TDL/WhatsAppSender.tdl`:

| Formula | Meaning |
| --- | --- |
| `WAFolder` | Folder the invoice PDF is written to (default `C:\Users\Admin\OneDrive\Export`). Created if missing. |
| `WAServiceUrl` | Address of the WhatsApp service (default `http://127.0.0.1:9340`). |
| `GetContacts` | Where the number comes from (default `$LedgerMobile`). |
| `Caption` | Text sent with the PDF. |

Files on the PC:

| Path | What |
| --- | --- |
| `%LOCALAPPDATA%\TallyWhatsAppSender\log.txt` | DLL log, one line per step. |
| `C:\ProgramData\TallyWhatsAppSender\logs\` | Service logs (rolled at 10 MB, 5 kept). |
| `C:\ProgramData\TallyWhatsAppSender\app\` | Service code, `node_modules`, WinSW and its XML (`WA_CHROME_PATH` is set there). |
| `C:\ProgramData\TallyWhatsAppSender\wwebjs-auth\` | The WhatsApp link. Delete it to unlink. |

Service commands (Administrator PowerShell):

```powershell
Get-Service TallyWhatsApp
Restart-Service TallyWhatsApp
```

---

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| Tally reports the COM call failed, or nothing happens on save | Re-run `scripts/install.ps1`, which prints `COM registration OK`, then **restart TallyPrime**. |
| *"the WhatsApp service on this PC is not answering"* | Check `Get-Service TallyWhatsApp` and the logs in `C:\ProgramData\TallyWhatsAppSender\logs\`. Re-run the installer if the service is missing. |
| *"WhatsApp is not logged in on this PC"* | Open http://127.0.0.1:9340/ and scan the QR code, then save the voucher again. |
| *"... is not on WhatsApp"* | The number in the party ledger has no WhatsApp account. Correct the ledger. |
| *"WhatsApp did not confirm the message within 60 seconds"* | The PC lost its internet connection or WhatsApp is slow. Check the chat on your phone before sending again. |
| *"no valid 10-digit mobile number"* | The ledger's **Mobile No.** is filled but is not a usable number. Correct it. |
| *"invoice PDF not found"* | The export failed. Check that `WAFolder` is writable and the voucher print format is valid. |
| `npm install failed` during install | Check the internet connection, then run the installer again. |
| *"Google Chrome not found"* in the service log | Run `scripts/install.ps1` again. It finds Chrome (normally `C:\Program Files\Google\Chrome\Application\chrome.exe`, installing it if missing) and sets `WA_CHROME_PATH` for the service. |
| Upgrading from 1.1.0 or older | Run the new `scripts/install.ps1`. It removes the old Selenium files; the old Chrome profile in `%LOCALAPPDATA%\TallyWhatsAppSender\chrome-profile` is no longer used and can be deleted. WhatsApp must be linked once more through the QR page. |
| The voucher is **not saved** after the prompt | See the note below. |
| TDL fails to load | Remove the line(s) the compiler complains about. The `EXPORT REPORT`/`SV*` variables are the most version-sensitive. |

### Notes / known limitations

* `On: Form Accept` runs the send routine while the voucher is being accepted.
  On TallyPrime the voucher is still saved normally, so the function does **not**
  re-issue `FORM ACCEPT`. If a particular build leaves the voucher unsaved, add a
  second `On` handler:

  ```tdl
  [#Form: Sales Color]
      On : Form Accept : Yes : CALL : WA_SendInvoiceOnWhatsApp
      On : Form Accept : Yes : Form Accept
  ```

  Only add the second line if you see the voucher not being saved, otherwise
  the form may be accepted twice.
* `whatsapp-web.js` drives WhatsApp Web and can break when WhatsApp changes
  its site. The fix is usually a newer `whatsapp-web.js`: update
  `service/package.json`, publish a new release and run the installer again.
* The service runs as LocalSystem so it can read the PDF from any user's
  folder. It only accepts `.pdf` paths, and only from this PC.
* The TDL uses `SVExportFormat`, `SVPrintFileName`, `SVOpenFileAfterExport` and
  `EXPORT REPORT` for the PDF. If your TallyPrime build rejects one of them,
  delete that line and export using Tally's own print configuration.

---

## Credits

Architecture inspired by
[`tejavarma-aln/TallyWhatsappSender`](https://github.com/tejavarma-aln/TallyWhatsappSender).
