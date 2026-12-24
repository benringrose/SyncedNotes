# SyncedNotes

Offline-first Markdown notes as an installable web app (PWA), built with **ASP.NET Core 10**, **Entity Framework Core** and **SQLite**, with **Bootstrap 5** and **jQuery** on the front end.
Sign in with a **passkey**, write in Markdown with a live preview, and keep working without a connection. Everything syncs when you're back online.

![SyncedNotes on the desktop: binders and tags in the sidebar, the note list, and the Markdown editor with a highlighted C# code block](screenshots/desktop-light.jpg)

<p>
  <img src="screenshots/desktop-dark-cards.jpg" alt="Card view in the dark theme with coloured notes" width="64%">
  <img src="screenshots/phone-note.jpg" alt="A note's preview on a phone" width="30%">
</p>

## Features

**Getting started**
- A short **onboarding tour** introduces binders, search, the command palette and offline mode, then points to slash commands, reminders, sharing and export. A new account sees it once, on whichever device it's used first. Take it again from the account menu, or type `>tour` in the command palette.

**Writing**
- Notes are stored as **Markdown**. The editor has edit, split and preview modes (<kbd>Ctrl</kbd>+<kbd>E</kbd>), a formatting toolbar, and smart lists: <kbd>Enter</kbd> continues a list and <kbd>Tab</kbd> indents.
- GitHub-flavoured Markdown: tables, task lists you can tick in the preview, and wiki links such as `[[Another note]]`.
- **Code blocks with syntax highlighting** (highlight.js, about 40 languages including C#, SQL, PowerShell, TypeScript and Python) and a copy button.
- **Slash commands** for quick inserts. Type <kbd>/</kbd> at the start of a line or after a space, keep typing to filter, and press <kbd>Enter</kbd>:
  - `/table`, `/code` (or `/sql`, `/csharp`, `/js` and so on for a highlighted block), `/todo`, `/divider`, headings, lists and quotes. `Buy milk /todo` turns the line into a checklist item.
  - `/date`, `/longdate`, `/time` and `/now` insert today's date or the current time. The menu shows exactly what you'll get.
  - `/link`, `/wikilink` and `/image`.
  - <kbd>Ctrl</kbd>+<kbd>Z</kbd> brings back what you typed. `and/or` and URLs never open the menu, and you can turn it off under **Settings → Editor**.
- **Find and replace** in the editor with <kbd>Ctrl</kbd>+<kbd>F</kbd> and <kbd>Ctrl</kbd>+<kbd>H</kbd> (<kbd>Cmd</kbd>+<kbd>Option</kbd>+<kbd>F</kbd> on a Mac). Matches are highlighted as you type, and you can match case, match whole words or use regular expressions, with `$1` in the replacement.
- **Focus mode** (<kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>\\</kbd>) hides the sidebar and the note list. In focus mode, **typewriter scrolling** keeps the line you're writing in the middle of the screen as you type or move with the keyboard. You can have it always on or turn it off under **Settings → Editor**, or toggle it from the command palette.
- A **word count and reading time** under the editor. The estimate uses an average reading speed of 238 words a minute, plus a few seconds for each image, and it's also shown in **Note info**.
- **Undo and redo** that group typing by word. Note actions (archive, move, trash, pin, recolour) can be undone with <kbd>Ctrl</kbd>+<kbd>Z</kbd> or the toast's Undo button.
- **Paste or drop images** into a note. They're stored on the device and uploaded on the next sync.
- **Attach any other file**, such as a PDF, Word document or spreadsheet: drop it onto the note, paste it, or use the paperclip button. It appears in the preview as a download link with a file-type icon and its size. Files are only ever downloaded, never opened inside the app, and like images they work offline and are limited to 15 MB each.

**Organising**
- **Binders** for categories. Work, Home, Business and Sport are created for you, and each binder can have its own colour and icon.
- **Tags**, **pinned notes**, an **archive**, and a **trash** that keeps notes for 30 days.
- **Note colours and icons**, chosen from Bootstrap Icons or emoji.
- **Sort** by date modified, date created, title or a custom drag-and-drop order. Show notes as a **list or cards**.
- **Drag and drop**:
  - Reorder notes and binders.
  - Drop notes onto a binder, tag, Pinned, Archive or Trash.
  - Drop images and other files onto an open note to attach them, or `.md` files anywhere else to import them.
- **Search** titles, content and tags, with matches highlighted. Narrow it down with `"exact phrases"`, `#tag`, `binder:Work`, `is:pinned`, `has:image`, and dates such as `created:2026-05` or `updated:7d` (see [Searching](#searching)).
  - It forgives typos: "meetnig" finds "meeting". Exact matches come first, and notes that only match with a typo are listed after them under **Close matches**.
  - Accents don't matter, so "cafe" finds "café".
  - The empty search box lists your **recent searches**. Pick one with the arrow keys and <kbd>Enter</kbd>, or press <kbd>Delete</kbd> to forget it.
- **Share a note read-only** through a public link that expires after an hour, a day, a week, a month, 90 days or a year, or never. You can change the expiry or turn the link off at any time, and see how often it has been opened.

**Reminders**
- Set a **reminder** on any note with the bell button or <kbd>Alt</kbd>+<kbd>R</kbd>: pick In 1 hour, This evening, Tomorrow morning or Next week, or choose a date and time.
- Reminders sync to all your devices. The **Reminders** view lists them in the order they're due, and a reminder that's due is highlighted, with **Snooze 1 hour** and **Done** buttons on the note.
- **Push notifications**, delivered through the service worker even when the app is closed. The notification's Snooze and Done buttons work offline too.
- Uses standard Web Push, so there's no third-party account, SDK or API key to set up: the server signs its messages with its own key (VAPID) and encrypts them end to end, so the push service can't read your notes.

**Offline and sync**
- Works offline from the first visit: a service worker caches the app and IndexedDB stores your notes.
- Sync runs in the background, including Background Sync once the tab is closed (Chromium browsers).
- Field-level merging means edits to different properties of the same note on two devices are combined. If both devices edit the text, nothing is lost: the second version is saved as a separate "conflicted copy".
- **Light, dark and system themes.** The theme is applied before the page paints, remembered on the device and synced to your other devices.
- **Responsive layout**: three panes on desktop, two on tablets, one on phones.

**Installable app (PWA)**
- Install it on Windows, macOS, Android, iOS or ChromeOS. It includes an app icon (including maskable icons), app shortcuts (New note, Search), and screenshots for the install dialog.
- Appears in the system **share sheet** and can be set to **open `.md` files**.
- Asks before updating to a new version.

**Security**
- **Passkey sign-in** (WebAuthn) using the passkey support built into ASP.NET Core Identity in .NET 10. There are no passwords to leak.
- Account recovery with one-time **recovery codes** (stored hashed) plus a server command-line tool.
- **App lock** hides your notes after a period of inactivity, when you switch away, or when the app is opened. Unlock with your passkey or an optional PIN.
  - The lock is **enforced by the server**: a locked session gets HTTP 423 from every notes API.
  - It also works offline.
- **Honey traps** block scanners, bots and intruders: decoy pages, an invisible link and form field, and usernames such as `root`. Whoever triggers one loses their IP address, their account or both, on the server and in Cloudflare Zero Trust, and you get an email. See [Honey traps](#honey-traps).
- Built for one person, but every account only ever sees its own notes. By default only the first account can register.
- Other protections:
  - A strict Content Security Policy with no inline scripts.
  - CSRF protection on every API.
  - Rate-limited sign-in, unlock and integration endpoints.
  - Hashed API tokens.
  - Quick-add links protected by Fetch Metadata.
  - Attachments are checked on the server. Images are recognised by their content, not their name or declared type. Every other file is served only as a download, in a sandbox, and a type a browser could run (HTML, SVG, XML, JavaScript) is sent as plain binary.
  - Public links that can't be guessed (192 random bits), are rate-limited, are kept out of search engines, and show the same "not available" page whatever the reason.

**Keyboard and integrations**
- A **command palette** (<kbd>Ctrl</kbd>+<kbd>K</kbd>) for jumping to notes, tags (`#`), binders (`@`) and every command (`>`). Press <kbd>?</kbd> to see all keyboard shortcuts.
- **Microsoft PowerToys Command Palette**: add and search notes from <kbd>Win</kbd>+<kbd>Alt</kbd>+<kbd>Space</kbd>. Use Bookmarks with no installation, or the optional native extension in [`tools/PowerToys`](tools/PowerToys/README.md).
- A quick-add URL (`/new?title=…&text=…&tags=…&binder=…`), a bookmarklet, and a token-authenticated API.
- **Export a note or a binder as HTML or PDF**, with code highlighting kept. Use a note's **⋮** menu or right-click menu, a binder's **⋯** menu, or the command palette. Both work offline.
  - The **HTML** file is self-contained: styles and images are included, there are no scripts, and it follows the reader's light or dark setting. Attached files stay links to the server.
  - **PDF** opens the print dialog; choose *Save as PDF*. The paper is always light. Long code lines wrap instead of being cut off.
  - A binder starts with a contents page, and each note begins on a new page. Notes appear in the same order as the binder's list, and wiki links between them become links within the document.
- Export every note as a `.zip` of Markdown files with YAML front matter, images and attached files. Import `.md` and `.txt` files.

## Getting started

Requirements: the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```bash
dotnet dev-certs https --trust
```

```bash
dotnet run --project SyncedNotes --launch-profile https
```

Open <https://localhost:7022>. On the first visit you create your account: choose a username, then create a passkey with Windows Hello, Touch ID or Face ID, your phone, or a security key. Save the recovery codes it shows you.

> Passkeys only work over **HTTPS** or on `localhost`, and they're tied to the host name. Decide on the final domain before you register (see `Passkeys:ServerDomain` below).

The database is created and migrated automatically in `SyncedNotes/App_Data/syncednotes.db`.

## Configuration

Settings live in `appsettings.json` and can be overridden with environment variables (`Section__Key`):

| Setting | Default | Description |
| --- | --- | --- |
| `DataDirectory` | `./App_Data` | Folder for the SQLite database. Notes, images and attached files, accounts and data-protection keys are all in one file. |
| `ConnectionStrings:Default` | *(empty)* | Full SQLite connection string. Overrides `DataDirectory`. |
| `Auth:Registration` | `FirstUserOnly` | `FirstUserOnly`, `Open` (anyone can create an account; each sees only their own notes) or `Closed`. |
| `Auth:SessionDays` | `60` | How long a device stays signed in without being used (sliding). |
| `Passkeys:ServerDomain` | *(request host)* | The WebAuthn relying-party ID. Set this if the app is reachable under several host names. |
| `WebPush:Enabled` | `true` | Sends reminder notifications. When `false`, reminders still sync and show in the open app, but nothing is pushed. |
| `WebPush:Subject` | *(app's HTTPS address)* | The contact that push services see with each message: a `mailto:` or `https:` URI. Some push services, such as Apple's, require one, so set it if the app isn't served over HTTPS. |
| `WebPush:PublicKey`, `WebPush:PrivateKey` | *(generated)* | The VAPID key pair, base64url-encoded. When they're not set, a key pair is generated on first start and kept in the database. Set both or neither. Changing the key turns notifications off on every device until it's turned on again. |
| `WebPush:AllowedHosts` | *(empty)* | Extra push service host names. The server only sends push messages to the push services that browsers use (Google, Mozilla, Microsoft and Apple), so a browser can't point it at another address. |
| `HoneyTraps:Enabled` | `true` | Turns the [honey traps](#honey-traps), and the blocks they made on this server, on or off. |
| `HoneyTraps:Block` | `Both` | What a trap blocks. `Both`: the IP address, plus the account when the visitor is signed in. `UserOrIpAddress`: the account when the visitor is signed in, otherwise the IP address. `IpAddress` or `User`: only that. |
| `HoneyTraps:IpBlockDays` | `30` | Days until an IP address is unblocked. `0` means never. Accounts stay blocked until you unblock them. |
| `HoneyTraps:NeverBlock` | *(empty)* | IP addresses and CIDR ranges that are never blocked, separated by commas, such as `203.0.113.7, 2001:db8:1::/48`. |
| `HoneyTraps:ExtraPaths` | *(empty)* | More decoy paths, separated by commas, such as `/admin, /old-site`. Each also covers everything below it. |
| `HoneyTraps:Email:Enabled` | `true` | Emails an alert for each triggered trap, once `To` and `Host` are set. |
| `HoneyTraps:Email:To` | *(empty)* | Who gets the alerts. Separate several addresses with commas. |
| `HoneyTraps:Email:From` | *(SMTP user or recipient)* | The sender. |
| `HoneyTraps:Email:Prefix` | `[ALERT]` | The text that the subject and the signature of every alert start with. |
| `HoneyTraps:Email:Host`, `Port`, `UserName`, `Password` | port `587` | The SMTP server. Put the password in an environment variable. |
| `HoneyTraps:Email:Security` | `Auto` | `Auto` uses TLS on port 465 and requires STARTTLS on any other port. Or choose `StartTls`, `Tls`, or `None` for a mail relay on your own network. |
| `HoneyTraps:Cloudflare:Enabled` | `true` | Also adds blocked IP addresses to a Cloudflare Zero Trust list, once the three settings below are set. |
| `HoneyTraps:Cloudflare:AccountId`, `ListId`, `ApiToken` | *(empty)* | Your Cloudflare account, the list, and an API token with the **Zero Trust Write** permission. Put the token in an environment variable. |
| `DisableBackgroundCleanup` | `false` | Turns off the job that empties trash older than 30 days and removes unused images and files. |

## Deploying

```bash
dotnet publish SyncedNotes -c Release -o ./publish
```

- Run it behind a reverse proxy that terminates HTTPS, such as a Cloudflare Tunnel, Caddy, nginx, IIS or Azure App Service. Behind a proxy:
  - Set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so the app sees the original scheme and the visitor's IP address. Sign-in attempts are rate-limited per IP address, so without this setting every visitor shares the proxy's address and its limit.
  - Pass the original `Host` header through. Caddy does this by default; in nginx, add `proxy_set_header Host $host;`. Passkeys are tied to the domain, and the links that the quick-add API returns use it too.
- Put `DataDirectory` on persistent storage. Notes, images, attached files and settings all live in the one SQLite database. While the app is running, back it up with `sqlite3 syncednotes.db ".backup backup.db"`. With the app stopped, you can copy `syncednotes.db`, plus `syncednotes.db-wal` if it exists.
- The data-protection keys that protect sign-in cookies are stored in the database, so restarts and redeploys don't sign anyone out.
- For reminder notifications, the server needs outbound HTTPS access to the push services: `fcm.googleapis.com` (Chrome and other Chromium browsers), `updates.push.services.mozilla.com` (Firefox), `*.notify.windows.com` (Edge on Windows) and `*.push.apple.com` (Safari). Set `WebPush:Enabled=false` to turn notifications off.
- For honey trap alerts, the server needs outbound access to your SMTP server, and to `api.cloudflare.com` if you use the Cloudflare list.

### With Docker and a Cloudflare Tunnel

The [`docker`](docker) folder builds the image straight from this GitHub repository, so it's all a server needs. It runs the app behind a [Cloudflare Tunnel](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/), and **the server publishes no ports**:

- The app is on an internal Docker network. Nothing outside the Compose project can connect to it.
- The app's only route out is a separate `push` network, which it uses to send reminder notifications to the browsers' push services, and for the [honey traps'](#honey-traps) emails and Cloudflare updates.
- The `cloudflared` container is the only other container on that network. It opens an outbound connection to Cloudflare, and Cloudflare sends visitors' requests for `https://DOMAIN` back through it to the app.
- Cloudflare serves HTTPS, so the server needs no certificate and no open inbound ports.

You need Docker with Compose (`docker compose`) and BuildKit, which is the default builder since Docker 23. You also need a domain that uses Cloudflare for its DNS. Because the repository is private, the build signs in to GitHub with a personal access token.

1. Create a [fine-grained personal access token](https://github.com/settings/personal-access-tokens/new) with access to only this repository and the **Contents: Read-only** permission.
2. Create the tunnel in the Cloudflare dashboard. The labels below are the current ones; Cloudflare's [guide to creating a tunnel](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/get-started/create-remote-tunnel/) has the latest.
   1. Go to **Networking** > **Tunnels**, select **Create a tunnel** and give it a name.
   2. The dashboard then shows a command for installing the connector. Copy the token from it: the long string that starts with `eyJ`. You don't need to run the command.
   3. On the tunnel's **Routes** tab, select **Add route** > **Published application**. Choose the host name for the app, such as `notes.example.com`, and set the service URL to `http://syncednotes:8080`.

   The route creates a DNS record for the host name, so if the name already has an `A`, `AAAA` or `CNAME` record, delete that first.
3. Copy the `docker` folder to the server, and in that folder create your settings file:

   ```bash
   cp .env.example .env
   ```

   In `.env`, set `GIT_PAT` to the GitHub token, `TUNNEL_TOKEN` to the tunnel's token and `DOMAIN` to the host name from the route. The file describes the other settings.

4. Build and start the app and the tunnel:

   ```bash
   docker compose up -d --build
   ```

   The tunnel shows as healthy in the dashboard after a few seconds, and the app is at `https://DOMAIN`.

To update, run these two commands in the `docker` folder. The first gets the latest `cloudflared`. The second rebuilds the app from the latest commit, because BuildKit checks the branch for new commits on every build, and restarts whatever changed. To build another branch or a tag, set `GIT_REF` in `.env`.

```bash
docker compose pull cloudflared
```

```bash
docker compose up -d --build
```

- **Network access.** The server needs outbound access to Cloudflare on port 7844 (UDP and TCP), to the push services on port 443 (see [Deploying](#deploying)), and to GitHub and NuGet while it builds. It needs no inbound ports, so your firewall can block everything except what you use to manage the server, such as SSH.
- **Keep the app's port unpublished.** The app trusts the `X-Forwarded-For` and `X-Forwarded-Proto` headers that Cloudflare sets. That's how it sees each visitor's address for the sign-in rate limits, and that they used HTTPS, which passkeys require. It's safe only because nothing but `cloudflared` can reach the app. Don't add `ports:` to the `syncednotes` service, because anyone who connected directly could set those headers themselves.
- **Only the server can reach the app directly.** Like any Docker network, the internal networks are reachable from the server itself, at the container's own address, but not from other machines or from containers that are not on them.
- **Moving from the earlier Caddy setup?** Keep the same `DOMAIN`, so existing passkeys keep working. Delete the domain's DNS record that pointed at the server before you add the route. Then run `docker compose up -d --build --remove-orphans` once, which removes the old Caddy container. You can then close ports 80 and 443.
- The GitHub token reaches the build only as BuildKit's `GIT_AUTH_TOKEN` secret, so it's never stored in the image, its layers or its history. If the build can't fetch the repository, check the token first. Some older Docker Compose releases didn't pass `.env` values to build secrets, so if the token is right, update Compose or set it in the shell with `export GIT_PAT=…`.
- **Monitoring.** The app has metrics and health checks for a monitoring system such as [Prometheus](https://prometheus.io), on port 9464, which serves nothing else and isn't published: `/metrics` (requests, outgoing calls and the .NET runtime; nothing about people or notes), `/health` (503 when the database can't be reached) and `/alive`. The tunnel's own metrics are at `syncednotes-cloudflared:2000/metrics`. To read them, connect your monitoring container to the network `syncednotes-monitoring` and use `http://syncednotes:9464/metrics`. Never add a route to port 9464 in the Cloudflare dashboard, because it has no sign-in. To turn it off, remove `Monitoring__Port`. Without Docker, set `Monitoring:Port` and let the app listen on that port as well (`ASPNETCORE_HTTP_PORTS`).
- **Notifications off.** To turn off reminder notifications, set `NOTIFICATIONS=false` in `.env`. You can then also remove `- push` from the `syncednotes` service's networks in `docker-compose.yml`, so the app has no route out at all. The honey traps still block visitors on the server then, but can't send email or update Cloudflare.
- Both containers run as non-root users, on read-only file systems, without Linux capabilities. The app's database is in the `syncednotes_data` volume, so it survives rebuilds and updates.
- To back up, stop the app for a moment and archive the volume:

  ```bash
  docker compose stop syncednotes
  ```

  ```bash
  docker run --rm -v syncednotes_data:/data -v "$PWD":/backup --user root --entrypoint tar syncednotes -czf /backup/syncednotes-backup.tgz -C /data .
  ```

  ```bash
  docker compose start syncednotes
  ```

- To restore `syncednotes-backup.tgz`, run the same `stop` and `start` commands around this one:

  ```bash
  docker run --rm -v syncednotes_data:/data -v "$PWD":/backup --user root --entrypoint sh syncednotes -c 'rm -f /data/syncednotes.db* && tar -xzf /backup/syncednotes-backup.tgz -C /data'
  ```

### Lost every passkey and recovery code?

On the server, run:

```bash
dotnet SyncedNotes.dll recovery-codes <username>
```

With Docker, run `docker compose exec syncednotes dotnet SyncedNotes.dll recovery-codes <username>` in the `docker` folder instead.

Either way, this prints a fresh set of recovery codes. Sign in at `/Account/Recover`, then add a new passkey under **Settings → Security**.

### Honey traps

Honey traps are things that a person using the app never touches, but that scanners, bots and intruders do. Triggering one gets the visitor blocked straight away, and you get an email about it.

| Trap | Triggered by |
| --- | --- |
| **Decoy pages** | Opening a path that this app doesn't have but attack tools look for: `/wp-login.php`, `/.env`, `/.git/config`, `/phpmyadmin`, `/appsettings.json`, any `.php` file and so on. |
| **Decoy APIs** | Calling an admin or debug API that doesn't exist, such as `/api/admin` or `/api/users`. This is the one a signed-in intruder is most likely to find. |
| **Hidden link** | Following an invisible link on the sign-in pages. `robots.txt` tells crawlers to stay away from it, so well-behaved ones aren't caught. |
| **Hidden form field** | Filling in an invisible field on the sign-in, recovery or registration form. |
| **Decoy usernames** | Trying to sign in as `admin`, `administrator`, `root`, `sysadmin`, `superuser` or `webmaster`. A name that belongs to a real account isn't a trap. |

**What gets blocked**

- **IP addresses** get "Access denied" for everything. An IPv6 visitor's whole /64 network is blocked, because they can switch between its addresses at will.
- **Accounts** are signed out on every device and can't sign in. Their API tokens stop working and their reminders wait. Public links to their notes keep working.
- **Never blocked**: private addresses such as `192.168.1.5`, anything in `HoneyTraps:NeverBlock`, and requests from a reverse proxy that the app hasn't been told about, because blocking the proxy would block everyone. If you use a proxy, set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` (see [Deploying](#deploying)). You still get the email, and it says why nothing was blocked.
- **Links and images can't get anyone blocked.** A link or an image in a note or on another website could point at a trap, so requests that a page led the browser to don't count. That can't be told apart for a link opened from another program, such as a chat app, so don't open links to your own server that end in something like `/.env`.
- `/admin` isn't a trap, because you might try it yourself. Add it with `HoneyTraps:ExtraPaths` if you like.

**The email** says which trap was triggered, by whom (if they were signed in), their IP address, browser and country (if Cloudflare passes it on), what was blocked, and the commands to undo it. One visitor causes at most one email an hour, and at most 20 are sent in an hour. The server's log has every trigger.

#### Unblocking

See what's blocked:

```bash
dotnet SyncedNotes.dll blocks
```

Unblock an IP address or a username, or everything with `--all`:

```bash
dotnet SyncedNotes.dll unblock <IP address or username>
```

With Docker, run `docker compose exec syncednotes dotnet SyncedNotes.dll unblock …` in the `docker` folder instead. The server picks it up within 15 seconds, and the address is taken out of the Cloudflare list too. If you've locked yourself out, this is the way back in. Setting `HoneyTraps:Enabled` to `false` also lifts every block on the server, but doesn't change the Cloudflare list.

#### Blocking in Cloudflare Zero Trust

The server adds blocked addresses to a Zero Trust list and removes them when the block ends. An Access policy that uses the list then stops those visitors at Cloudflare, before they reach your server. You set this up once in the [Cloudflare dashboard](https://dash.cloudflare.com/):

1. Go to **Zero Trust** > **Reusable components** > **Lists** and select **Create manual list**. Name it, for example, `SyncedNotes blocked` and choose the list type for IP addresses.
2. [Create an API token](https://dash.cloudflare.com/profile/api-tokens) for your account with the **Zero Trust Write** permission (shown as **Zero Trust: Edit** in some places). Don't give it any other permission.
3. Find the list's ID. This prints the `id` and name of every list:

   ```bash
   curl "https://api.cloudflare.com/client/v4/accounts/<account ID>/gateway/lists" --header "Authorization: Bearer <API token>"
   ```

4. Set `HoneyTraps:Cloudflare:AccountId`, `ListId` and `ApiToken`, and restart the app. With Docker, they're `CLOUDFLARE_ACCOUNT_ID`, `CLOUDFLARE_LIST_ID` and `CLOUDFLARE_API_TOKEN` in `.env`.
5. Use the list in an Access policy. Without this step, Cloudflare knows the addresses but doesn't block them. Go to **Zero Trust** > **Access controls** > **Applications**.
   - **If the app isn't behind Access yet**, create a **Self-hosted** application for its host name, with one policy: action **Bypass**, **Include** *Everyone*, **Exclude** *IP list* > your list. Everyone else reaches the app as before, and Access turns the addresses in the list away.
   - **If you already use Access for the app**, add a policy above the others: action **Block**, **Include** *IP list* > your list. If one of your policies is a **Bypass** policy, add the list to its **Exclude** rules instead, because Access checks Bypass policies before Block ones.

Use a list just for this. The server leaves entries that you added yourself alone, but a list holds at most 1,000 entries on most plans. That's also why blocked addresses expire after 30 days by default. If Cloudflare can't be reached, the address is still blocked on the server, and the server keeps trying.

## Using SyncedNotes

### Keyboard shortcuts

| Action | Shortcut |
| --- | --- |
| Command palette | <kbd>Ctrl</kbd>+<kbd>K</kbd> (or <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>P</kbd> for commands) |
| New note | <kbd>Alt</kbd>+<kbd>N</kbd> |
| Search | <kbd>/</kbd> or <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>F</kbd> |
| Save and sync now | <kbd>Ctrl</kbd>+<kbd>S</kbd> |
| Edit / split / preview | <kbd>Ctrl</kbd>+<kbd>E</kbd> |
| Pin, archive, trash | <kbd>Alt</kbd>+<kbd>P</kbd>, <kbd>Alt</kbd>+<kbd>A</kbd>, <kbd>Alt</kbd>+<kbd>Delete</kbd> |
| Remind me about the note | <kbd>Alt</kbd>+<kbd>R</kbd> |
| Next / previous note | <kbd>Alt</kbd>+<kbd>↓</kbd> / <kbd>Alt</kbd>+<kbd>↑</kbd> |
| List or cards, theme | <kbd>Alt</kbd>+<kbd>V</kbd>, <kbd>Alt</kbd>+<kbd>T</kbd> |
| Sidebar, focus mode | <kbd>Ctrl</kbd>+<kbd>\\</kbd>, <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>\\</kbd> |
| Lock the app | <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>L</kbd> |
| Settings | <kbd>Ctrl</kbd>+<kbd>,</kbd> |
| Undo / redo (text, or the last note action when not typing) | <kbd>Ctrl</kbd>+<kbd>Z</kbd> / <kbd>Ctrl</kbd>+<kbd>Y</kbd> |
| Insert menu: table, code block, checklist, date… | <kbd>/</kbd> at the start of a line or after a space |
| Bold, italic, strikethrough, link, inline code | <kbd>Ctrl</kbd>+<kbd>B</kbd>, <kbd>Ctrl</kbd>+<kbd>I</kbd>, <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>X</kbd>, <kbd>Ctrl</kbd>+<kbd>K</kbd>, <kbd>Ctrl</kbd>+<kbd>`</kbd> |
| Numbered, bulleted, checklist | <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>7</kbd> / <kbd>8</kbd> / <kbd>9</kbd> |

On macOS, use <kbd>⌘</kbd> instead of <kbd>Ctrl</kbd>, and <kbd>⌃</kbd><kbd>⌥</kbd> instead of <kbd>Alt</kbd>. Press <kbd>?</kbd> in the app for the full list.

### Searching

The search box searches the notes in the current view (all notes, a binder, the archive and so on). A note matches only if it matches every word and filter, so `binder:Work is:pinned report` finds pinned notes in Work that mention "report". The funnel button in the search box lists the filters and adds them for you.

| Search | Finds notes |
| --- | --- |
| `leg day` | containing both words anywhere in the title, text or tags |
| `"leg day"` | containing the exact phrase |
| `#health` | with a tag that starts with "health" |
| `binder:Work` | in the Work binder. If no binder has exactly that name, binders whose name starts with it. Quote names with spaces: `binder:"Side projects"` |
| `is:pinned` | that are pinned |
| `has:image` | that contain an image |
| `created:2026-05-31` | created on that day. `created:2026-05` is the whole month and `created:2026` the whole year. `today` and `yesterday` work too |
| `updated:7d` | edited in the last 7 days. Use `h` for hours, `d` days, `w` weeks, `m` months and `y` years |
| `created:>=2026-01-01` | created on or after a date. `>` is after, `<` before and `<=` on or before. `created:<1y` is more than a year ago |
| `updated:2026-01-01..2026-03-31` | edited between two dates, including both. Leave out either end for an open range: `created:2026-01..` |

Dates are days in your own time zone. Operator names and values aren't case-sensitive. If a filter can't be understood, such as a binder that doesn't exist or `created:2026-02-30`, nothing matches and the list explains why. The same filters work in [PowerToys](#powertoys-command-palette) search, in the integration API (`GET /api/v1/quick/notes?q=…&tz=Europe/London`) and in search links (`/?q=…`).

Words and `#tags` forgive typos in the app: a wrong, missing or extra letter, or two letters swapped. Words of 4 to 7 letters can have one typo and longer words two. Shorter words, words with numbers, quoted phrases and the other filters must match exactly. Notes that match exactly come first, and notes that only match with a typo come after them under **Close matches**, with the words they matched highlighted. Accents are ignored, so `cafe` finds "café". The integration API and PowerToys search match exactly.

When the search box is empty, selecting it lists your last 8 searches on this device. A search is added when you press <kbd>Enter</kbd> or open a note from the results. Pick one with the arrow keys and <kbd>Enter</kbd>, or press <kbd>Delete</kbd> to forget it. **Clear** in the list, or **Clear recent searches** in the command palette, forgets them all. They are removed when you sign out.

### Offline and sync

Every change is written to the device first (IndexedDB) and marked as pending. Changes are pushed when you're online: shortly after you stop typing, every minute, whenever the app comes back into view, and through Background Sync after the app is closed. The status at the bottom of the sidebar shows "Synced", "N to sync" or "Offline". Click it, or press <kbd>Ctrl</kbd>+<kbd>S</kbd>, to sync immediately.

How changes from two devices are combined:
- If two devices change **different things** in the same note (for example, one pins it while the other edits its text), both changes are kept.
- If both devices change the **text**, the version that synced first stays. The other is saved as *"Title (conflicted copy …)"*, and you get a toast with a link to it.

### Reminders and notifications

- **Setting a reminder.** Open a note and select the bell button, press <kbd>Alt</kbd>+<kbd>R</kbd>, or right-click a note in the list and select **Remind me…**. Choose a preset or a date and time. The note then shows the reminder next to its binder, and the bell turns orange. Select the bell again to change or remove the reminder. Setting, changing and removing a reminder can be undone, like other note actions.
- **When it's due.** Every device where notifications are on shows a notification, even if SyncedNotes is closed. Select it to open the note, or select **Snooze 1 hour** or **Done**. In the app, a due reminder is highlighted in the list and has a banner on the note with the same two buttons. **Done** removes the reminder. The Reminders view keeps every note with a reminder, including archived notes, until you remove it.
- **Turning on notifications.** Notifications are turned on separately on each device and browser, under **Settings → Notifications**, or from the prompt after you set your first reminder. The browser asks for permission. **Send a test** checks that they arrive, and the device list shows every device that gets your notifications, where you can remove one. Signing out turns notifications off on that device.
- **iPhone and iPad.** Safari only allows notifications from web apps on the Home Screen (iOS 16.4 or later). Select **Share → Add to Home Screen**, open SyncedNotes from there, and then turn notifications on.
- **Without notifications.** If notifications aren't on, the app shows an alert when a reminder comes due while it's open.
- **Privacy.** Notifications show the note's title and the start of its text. While the **app lock** is on, they show only "Reminder", without the note's title or text and without the Snooze and Done buttons, so the lock can't be bypassed from a notification. A notification for an account that isn't the one signed in on the device is shown the same way.
- **If the server was offline.** A reminder that's missed while the server is down is sent when it comes back, as long as that's within 24 hours. Older ones aren't sent, but they still show as due in the app.

### App lock

Turn it on under **Settings → Security**:
- **When it locks**: after 1 minute to 4 hours of inactivity, as soon as you leave the app, or never automatically. You can also make it lock every time the app is opened.
- **Unlock**: with a passkey or an optional 4–12 digit PIN. After 5 wrong PINs, only a passkey works.
- **Server enforcement**: the lock is stored in the encrypted sign-in cookie, so it can't be cleared from the browser's developer tools. While locked, the server refuses to send any notes (HTTP 423).

### Sharing a note

Open a note and choose **Share**: the share button at the top of the note, **Share read-only link…** in the note's menu or right-click menu, or "Share a read-only link" in the command palette. Pick how long the link lasts and choose **Create link**: the link is copied for you. Anyone who has it can read the note in a browser without signing in.

- **What visitors see**: the note's title, icon, colour, text, the images and files it uses, and when it was last edited. They don't see its tags, binder or your other notes, and they can't change anything: tasks can't be ticked, and links to your other notes are shown as plain text.
- **Always the latest version**: the link shows the note as it is on the server, so your edits appear once they've synced.
- **Expiry**: choose 1 hour, 1 day, 7 days, 30 days, 90 days, 1 year or never. You can change it later, which also turns an expired link back on.
- **Turning links off**: turn one link off in the share dialog, or see and turn off every link under **Settings → Sharing**. A link that's turned off stops working straight away, and sharing the note again creates a new link.
- **Trash and deletion**: links pause while their note is in the trash and work again if you restore it. Deleting a note forever deletes its links. Expired links are cleaned up 30 days after they expire.
- **Views**: each link shows how many times it has been opened and when it was last opened. Your own visits while signed in aren't counted.
- **Privacy**: shared pages are never cached and ask search engines not to index them. Each address can open 300 shared pages or images a minute. Note that a link works for anyone who has it, so share it only with people you'd show the note to.

### PowerToys Command Palette

There are two ways to connect it. Both are described in detail in [`tools/PowerToys/README.md`](tools/PowerToys/README.md).

1. **No install.** Command Palette Bookmarks support `{placeholders}`. Add bookmarks for these URLs; the exact URLs for your server are listed under **Settings → Integrations**:
   - New note: `https://your-server/new?text={note}`
   - New note with title: `https://your-server/new?title={title}&text={note}`
   - Search: `https://your-server/?q={search}`
2. **Native extension.** It adds notes without opening a browser, searches as you type, and adds an "Add note to SyncedNotes" fallback. Build it with Visual Studio, then paste an API token from **Settings → Integrations**.

## Project layout

```
SyncedNotes/
  Program.cs              Composition root: EF Core/SQLite, Identity + passkeys, cookies, rate limits, pipeline
  Data/                   Entities, AppDbContext, EF Core migrations
  Auth/                   Passkey sign-in, app-lock claim, recovery codes, API tokens, registration policy
  Endpoints/              Minimal APIs: auth, session/lock, account, sync, attachments (images and files), export, quick API, push devices, sharing
  Sync/                   Sync protocol models, merge rules (SyncService), validation
  Reminders/              Background service that sends due reminders
  HoneyTraps/             Traps, block list, Cloudflare Zero Trust list, alert emails, and the blocks/unblock commands
  WebPush/                Web Push: message encryption (RFC 8291), VAPID (RFC 8292), push service allowlist, sender
  Services/               Seeding, export (.zip), public links, cleanup job, service-worker generator
  Infrastructure/         CSRF/lock filters, security headers, quick-add link guard, metrics and health checks
  Pages/                  Razor Pages: app shell, sign-in, register, recover, offline, shared note (/s/{token})
  ServiceWorker/sw.js     Service worker (served from /sw.js with a content hash)
  wwwroot/js/core/        util, IndexedDB, sync engine and WebAuthn helpers (shared with the service worker)
  wwwroot/js/app/         jQuery UI modules: store, search (query language, typo-tolerant matching, search box), editor, list, sidebar, commands/palette, export (HTML/PDF), sharing, lock, settings, reminders, onboarding tour, PWA
  wwwroot/js/public/      Script for the shared-note page
  wwwroot/css/export.css  Styles for exported HTML files and PDFs (inlined into every HTML export)
docker/                   Dockerfile and docker-compose.yml that build the app from this repository and run it behind a Cloudflare Tunnel
screenshots/              README screenshots
tests/SyncedNotes.Tests/  xUnit integration tests (WebApplicationFactory)
tests/e2e/                End-to-end tests (Playwright + virtual passkey authenticator) and screenshot script
tests/js/                 Unit tests for front-end logic (Node's built-in test runner)
tools/PowerToys/          PowerToys Command Palette extension and setup guide
tools/icons/              Icon sources and the script that renders the PNG/ICO files
```

### How sync works

- **Change sequence.** Each user has a change sequence. Every write to a note, binder or preference gets the next number (`Rev`).
- **Pulling changes.** A client asks for everything after its cursor (`GET /api/sync?since=N`). The server reads the high-water mark before it queries, so concurrent writes are never skipped.
- **Pushing changes.** A client pushes the records it changed (`POST /api/sync`). Each record carries the revision it was based on and the names of the fields it changed.
- **Merging.** The server applies only those fields, so concurrent edits merge field by field. It detects real text conflicts with a separate `ContentRev`.
- **Deletes and IDs.** Deletes become tombstones so every device learns about them. IDs are GUIDs generated on the device, which is what lets you create notes offline.

## Development and tests

```bash
dotnet build
```

```bash
dotnet test
```

`dotnet test` runs the integration tests in `tests/SyncedNotes.Tests`. They exercise the HTTP API in an in-memory test server with a real SQLite database. They cover sign-in, recovery codes, app lock, sync and conflicts, images and file attachments, export, API tokens, public links (expiry, turning off, trash, images and files), honey traps (against a fake Cloudflare API and a small mail server), CSRF and rate limits, and checks that one account can't see another's notes.

The note search has unit tests that need only Node.js:

```bash
node --test tests/js/search.test.mjs
```

End-to-end tests run against a real server in Chromium, with a virtual passkey authenticator. Push messages are delivered to the service worker through the Chrome DevTools Protocol.

1. Start a server with registration open and an empty data folder:

   ```bash
   Auth__Registration=Open DataDirectory=/tmp/sn-e2e dotnet run --project SyncedNotes --urls http://localhost:5177
   ```

2. In another terminal, install the test tools:

   ```bash
   cd tests/e2e && npm install && npx playwright install chromium
   ```

3. Run the tests:

   ```bash
   npm test
   ```

4. Optionally, regenerate the README and install-dialog screenshots:

   ```bash
   node screenshots.mjs
   ```

To regenerate the icons after editing `SyncedNotes/wwwroot/icons/icon.svg` or `tools/icons/maskable.svg`, run `node tools/icons/render-icons.js` (this needs the `playwright` package).

## Third-party components

The server sends honey trap alerts with [MailKit](https://github.com/jstedfast/MailKit) (MIT).

All front-end libraries are served from `wwwroot/lib`, with their licence files, so the app never depends on a CDN and works offline:

| Library | Licence |
| --- | --- |
| Bootstrap 5.3 and Bootstrap Icons | MIT |
| jQuery 4 | MIT |
| marked | MIT |
| DOMPurify | Apache-2.0 / MPL-2.0 |
| highlight.js | BSD-3-Clause |
| SortableJS | MIT |
