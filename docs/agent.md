# Printers at other sites and computers

Some printers cannot be reached by the server: they stand behind the firewall of another site, or hang on the USB port of a workstation, or work only through a Windows driver. For these there is the **Setzerei Agent**, a small program that runs on a computer there and prints on behalf of the server.

Contents: [How it works](#how-it-works) · [Connect a computer](#connect-a-computer) · [What the agent may do](#what-the-agent-may-do) · [Printers](#printers) · [What happens on a failure](#what-happens-on-a-failure) · [Commands](#commands) · [Files](#files) · [Proxy and certificates](#proxy-and-certificates) · [Updates](#updates) · [Moving and replacing](#moving-and-replacing) · [Problems](#problems) · [Protocol](#protocol)

## How it works

- The agent opens the connection, always outwards, over HTTPS to the address of the server. Nothing has to be opened in the firewall of the site, and a normal web proxy is enough.
- Every computer has a key of its own. It is created when the computer is connected and can be revoked at any time on the server.
- The server never decides on its own what an agent touches: which queues and networks are cleared is set at the computer. See [below](#what-the-agent-may-do).
- An agent receives only the print data of the printers that are set up at its computer. Templates, values and other printers stay on the server.
- A printer at a computer is a normal printer: directory, queue, pool, redirection, web apps, automations and the print API work as with all others.

A **site** groups computers, with an address and somebody to call. Sites are optional.

## Connect a computer

You need the permission *Manage computers and sites* (`printers.computers`).

1. In Setzerei: *Printers → Computers → Connect a computer*. Enter a name and, if you like, a site and a printer group. The group decides who sees the computer and who may set up printers on it.
2. Bring the package `setzerei-agent-win-x64.zip`, `setzerei-agent-linux-x64.tar.gz` or `setzerei-agent-linux-arm64.tar.gz` to the computer and unpack it into the folder where it is going to stay. It contains .NET; nothing else has to be installed.
3. Copy the command from the page and run it in this folder, on Windows in a PowerShell opened with *Run as administrator*:

   ```bash
   setzerei-agent connect --server https://labels.example.com --code BCDF-GHJK-LMNP --networks 192.168.10.0/24 --service
   ```

   The code works once and expires after the time chosen on the page. After ten wrong codes within a minute from one address, or a hundred from all together, the server refuses every code for a moment, even a right one. `--networks` names the networks with printers; without network printers, leave it out. `--service` sets the agent up as a service that starts with the computer.
4. The page notices the connection and leads to the printers of the computer.

To try it without a service, leave out `--service` and start `setzerei-agent run` afterwards. The agent then runs until you close the window.

The address in the command is the *public address* from the settings, otherwise the one you opened the page with. The page warns if other computers cannot reach it.

### Requirements

| System | |
|---|---|
| Windows | x64, Windows Server 2019 or Windows 10 (1809) or newer |
| Linux | x64 or arm64 with glibc 2.38 or newer, `libicu` and `ca-certificates`; CUPS for USB printers |

On Windows the service runs under its own account `NT SERVICE\SetzereiAgent`, on Linux under a dynamic systemd user. To install the files yourself on Linux, unpack the package to `/opt/ictbaden`, run `connect` with `--data /var/lib/ictbaden/setzerei-agent` and use the unit `ictbaden-setzerei-agent.service` from the package. Use either this unit or `service install`, not both.

## What the agent may do

This is set at the computer, by its administrator, and cannot be changed from the server. The server only sees the result.

- **Queues of the operating system:** all queues with a real device are cleared at first. Queues that write files or send faxes, such as *Print to PDF*, are not, unless they are named exactly.

  ```bash
  setzerei-agent printers                          # what there is and what is cleared
  setzerei-agent printers only "Dispatch labels"   # only these; * stands for any characters
  setzerei-agent printers block "Office*"
  ```
- **Network printers:** none at first. Clear addresses or networks, and other ports if needed. Cleared ports are 9100, 9143, 515 and 6101.

  ```bash
  setzerei-agent networks allow 192.168.10.0/24
  setzerei-agent networks allow --ports 9101
  setzerei-agent networks remove 192.168.10.0/24
  ```

The agent checks every target itself. It resolves names itself, too, and speaks only to an address it has checked. There is no order that starts a program, reads a file or opens another kind of connection. A running agent takes over changes within a few seconds.

## Printers

On the page of the computer, *Reported queues* lists the queues with driver, version and connection. *Set up* creates the printer. Network printers at the site are found with the search on the page for adding printers, choosing the computer under *From where*; or enter them by hand and choose the computer under *Reached through*.

Queues get the finished printer data without conversion (RAW). The driver is not used for drawing, so the language of the printer (ZPL, EPL and so on) has to be right. Windows drivers are not installed by Setzerei.

*Computers → Drivers* shows all drivers and their versions at all computers and names drivers with mixed versions; the list can be exported as CSV.

## What happens on a failure

The same promises apply as for printers the server reaches itself: a job is printed at most once, and nothing is repeated once the first byte may have left.

| Situation | Result |
|---|---|
| Connection to the computer is lost, job not handed over | The job waits and starts when the computer is back. A redirection or a pool with another printer can take it. |
| Connection is lost during the transfer | The agent finishes the transfer and reports the result as soon as the server can be reached. The job waits for this answer. |
| The computer stays silent for about three minutes | The job becomes *unclear*. If the answer arrives later, it is noted at the job, but the decision stays with a person. |
| Agent or computer fails during the transfer | After the restart the agent reports that it had begun. The job becomes *unclear*. |
| Agent or computer fails before the first byte | The job is offered again. Nothing was printed. |
| The server restarts | The transfer goes on; the agent reports the result when the server is back. |
| The line is slow or breaks while the agent fetches the print data | The agent continues where it stopped. As long as data arrives, a large job may take any time; the others for this printer wait behind it. |
| No more data arrives for three minutes | The attempt ends and nothing was printed. After three attempts without any progress the job is *held*, so that the others can go on. Release it when the line works again. |

The agent never collects jobs in advance and does not print while the server cannot be reached: a job that could still be cancelled or redirected must not be printed there as well.

A computer counts as disconnected if it has been silent for 60 seconds (*Settings → Computers with an agent*). Setzerei then raises one alert for the computer, not one for each printer, and takes it back when the computer returns. A computer that does not return after it has been unblocked, or after a backup was restored, is reported in the same way. Alert rules can be limited to these events and to printer groups.

## Commands

```text
setzerei-agent connect --server <address> --code <code> [--service] [--networks <a;b>] [--fingerprint <sha256>] [--proxy <address>] [--allow-http]
setzerei-agent run
setzerei-agent status
setzerei-agent printers [allow|block|only <name>…]
setzerei-agent networks [allow|remove <network>… [--ports 9100;515]]
setzerei-agent server <address> [--fingerprint <sha256>]
setzerei-agent service install|uninstall [--user <account>]
setzerei-agent --version
```

`--data <folder>` chooses another data folder for every command. Exit code 0 means success, 1 an error, 2 a wrong call. Messages are in German.

`status` asks the server with the key of the computer, takes nothing over and may run next to the service. It returns 0 only if this computer is connected. Otherwise it returns 1 and names the reason: the agent does not run, the key is no longer valid, the computer is blocked, another computer works with the same key, the agent is too old, or the server cannot be reached.

## Files

Data folder: `%ProgramData%\ICT-Baden\Setzerei Agent` on Windows, `/var/lib/ictbaden/setzerei-agent` on Linux. Only the account of the service and administrators can read it.

| File | Content |
|---|---|
| `agent.key` | address of the server and the key; on Windows encrypted for this computer |
| `agent.json` | what is cleared: `printers`, `blocked`, `networks`, `ports`, `logLevel` |
| `agent.journal` | jobs whose transfer has begun and results the server has not confirmed. Do not delete it: it keeps a job from being printed twice. |
| `logs` | log files, 30 days |

If `agent.json` cannot be read, nothing is cleared.

## Proxy and certificates

- **Proxy:** the agent uses the proxy of the system or `HTTPS_PROXY`. `--proxy http://proxy:3128` sets another one. The proxy has to allow requests that stay open for 25 seconds.
- **Reverse proxy in front of the server:** a time limit of 60 seconds or more for answers is enough. Buffering does not matter.
- **Self-signed certificate:** the page adds `--fingerprint` to the command. The agent then accepts exactly this certificate. After a change of the certificate, run `setzerei-agent server https://… --fingerprint …`.
- **HTTP without encryption** is refused unless you add `--allow-http`. Everybody in the network can then read the key and the print data. Use it only for trials.

## Updates

Replace the program file and restart the service. The connection stays. **From 1.0.0,** set up the service once more, even if the agent runs: `setzerei-agent service uninstall`, then `setzerei-agent service install`, with the same `--data` and `--user` as the first time. If you copied `ictbaden-setzerei-agent.service` yourself, copy the new one over it, then run `sudo systemctl daemon-reload` and `sudo systemctl restart ictbaden-setzerei-agent`.

Agent and server may have different versions: they agree on a version of the protocol. If there is none in common, the computer shows *Agent too old* and takes no jobs. Update the server first, then the agents.

## Moving and replacing

- **The server gets a new address:** `setzerei-agent server https://new.example.com` at each computer.
- **A computer is replaced:** on its page choose *Sign in again* and run the command on the new computer. The printers stay as they are, the old key stops working at once.
- **A computer is lost or stolen:** *Block* on its page. Its key is refused immediately.
- **A copied computer** (image, cloned machine) uses the same key as the original. The one that is working keeps its place, the server refuses the other and raises an alert. Connect the copy with a code of its own. If the original is off or cut off when the copy starts, the copy takes its place, and the original is refused when it returns. What the original had begun to print is still noted at the job.
- **A computer is no longer needed:** stop the agent or block the computer, move or delete its printers, then delete it. A connected computer cannot be deleted by mistake. With *Settings → Computers with an agent → Delete unused ones after*, computers without printers disappear by themselves when they have been silent for that many days. This is off at first.
- **After a backup of the server was restored,** computers reconnect by themselves. Computers connected after the backup need a new code. Check blocked computers: a block that is younger than the backup is gone.

## Problems

| Message or symptom | What to do |
|---|---|
| *Disconnected* | Is the computer on? `setzerei-agent status` there [names the reason](#commands). |
| The code is not accepted | It works once. Create a new one on the page of the computer. |
| *Too many requests* when connecting | Somebody entered many wrong codes. Wait a minute and run the command again; the code stays valid. |
| *The print data does not get through* | The line to the computer is too slow or keeps breaking. The log of the agent names every interruption and how far it got. |
| After a crash the agent stays disconnected for up to two minutes | This happens only if `agent.journal` was deleted or restored: the server cannot tell the agent from a copied computer and waits until the previous one is silent for certain. |
| No queue reported | `setzerei-agent printers` shows blocked ones, too. Printers a person has connected for himself are invisible to a service; set them up for the whole computer. |
| *… is not allowed for the agent on the computer* | Clear the queue or the network [at the computer](#what-the-agent-may-do). |
| Certificate refused | Compare the fingerprint the agent shows with the one of the server, then repeat the command with `--fingerprint`. |

## Protocol

For those who watch the traffic. All requests come from the agent, as JSON over HTTPS below `/api/v1/agent`, with `Authorization: Bearer <key of the computer>`. Accounts and API keys are not accepted here, and the key of a computer is accepted nowhere else.

| Request | Purpose |
|---|---|
| `POST /enroll` | exchange the one-time code for a key; the only request without one |
| `POST /poll` | names what the agent has in hand and asks for work; stays open for up to 25 seconds |
| `GET /orders/{id}/data` | print data of an offered job, checked against its SHA-256; `Range` continues a broken transfer |
| `POST /report` | results, progress of fetching (`loaded`) and the list of queues; results are repeated until the server confirms |
| `GET /status` | whether this computer is connected and since when; changes nothing |

A job runs in fixed steps. The server offers it (`open`). The agent gets the data, connects to the printer and reports `ready`. Now the server marks the job as *being sent* and stores that it hands the job over, and only then tells the agent `send`. The agent writes this to its journal before the first byte. Whatever fails before this point can be repeated safely; whatever fails after it is never repeated.

Every start of an agent has a random `boot`. Each poll carries a rising `number`; one that was overtaken on the way changes nothing. `before` names the previous starts from the journal. If a second start appears while another one is connected, the server ends the open request of the first. If the first asks again within ten seconds, it is alive and the second is refused; otherwise the second is a restart and takes over. A start that does not name the previous one has to wait until that one is silent for certain. Results of a replaced start are still accepted for the jobs that were handed to it.

Both sides ignore fields they do not know. Each names the oldest and the newest version of the protocol it speaks.

The API for managing computers and sites is described in [api-printers.md](api-printers.md#9-computers-and-sites).
