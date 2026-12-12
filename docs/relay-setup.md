# Set up a stable Sound Relay address

## Free laptop relay

On Windows with Docker Desktop running, open `deploy/Start Sound Relay Docker.cmd`. The launcher starts the laptop Compose stack, opens the temporary public tunnel, and starts Sound Relay. In the desktop app, choose **Share online**, start sharing, then copy the HTTPS listening link and send the password separately. When sharing a browser tab, leave the host controls in the background. The selected tab stays in use and the listener opens the HTTPS link on their device.

The relay's laptop port is available only on loopback. The launcher creates a private publishing token in `deploy/.env.laptop`. The local stack allows one room and up to eight listeners. It tries Cloudflare first and uses the localhost.run backup when Windows OpenSSH is available. Close the launcher’s Sound Relay window to end the tunnel. The Docker relay stays ready locally for the next session. [Cloudflare Quick Tunnels](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/) · [localhost.run](https://localhost.run/docs/)

To stop the laptop containers, run this command from the source directory.

```powershell
docker compose --project-name sound-relay-laptop --env-file deploy/.env.laptop -f deploy/compose.yaml -f deploy/compose.laptop.yaml stop
```

## Named Cloudflare Tunnel

1. Configure a named tunnel with a public HTTPS hostname that you control.
2. Point its published application route to `http://127.0.0.1:43879` on the Sound Relay PC. Keep the tunnel connector running independently of Sound Relay.
3. Set `SOUND_RELAY_PUBLIC_URL` to the HTTPS origin before launching Sound Relay. Select **Share online** as usual.

The app binds only to loopback and validates that the public hostname reaches the current session before presenting a link. The hostname persists across connector restarts. Each share still gets new credentials, and restarting the desktop app ends the current share. [Cloudflare published application routes](https://developers.cloudflare.com/tunnel/concepts/routing/)

## Self-hosted relay

The desktop app opens one outbound TLS WebSocket and sends encrypted Opus packets. The server serves the browser player and forwards the same encrypted packets to every listener in the room. The host supplies one publishing credential to the server. Each listening session uses the password created in the desktop app. The default limits are eight listeners per room, 32 rooms, and 256 listeners overall.

### Deploy with Docker Compose

On a Linux server with Docker and Compose, use the extracted **Source ZIP**. Point a DNS record at the server, and make TCP ports 80 and 443 available. Caddy uses the hostname to obtain and renew its HTTPS certificate. Keep the relay's internal port private. [Caddy automatic HTTPS](https://caddyserver.com/docs/automatic-https)

1. From the source root, run `cp deploy/.env.example deploy/.env`, then `chmod 600 deploy/.env`. Set the public hostname in `SOUND_RELAY_DOMAIN` and set `SOUND_RELAY_HOSTED_TOKEN` to a random 64-character hexadecimal value. Generate one with `openssl rand -hex 32`. The token grants permission to publish on this relay.
2. Build and start the stack. The relay runs as a non-root user on a read-only filesystem. Caddy exposes HTTPS and forwards listener and publisher WebSockets.

   ```sh
   docker compose --env-file deploy/.env -f deploy/compose.yaml up -d --build --wait
   curl -fsS https://relay.example.com/healthz
   ```

3. Give the desktop app that same token and set `SOUND_RELAY_HOSTED_URL` to the public HTTPS origin before opening Sound Relay. Then choose **Share online**. Keep the publishing token separate from the listening password the app generates.

   For example, run these commands in PowerShell 7 from the extracted Windows ZIP folder. The prompt masks the publishing token and avoids writing it in shell history.

   ```powershell
   $env:SOUND_RELAY_HOSTED_URL = 'https://relay.example.com'
   $env:SOUND_RELAY_HOSTED_TOKEN = Read-Host 'Relay publishing token' -MaskInput
   try { Start-Process .\SoundRelay.exe }
   finally { Remove-Item Env:SOUND_RELAY_HOSTED_TOKEN }
   ```

The health URL returns HTTP 204 and an empty body. Use `docker compose --env-file deploy/.env -f deploy/compose.yaml ps` to check runtime health. `docker compose --env-file deploy/.env -f deploy/compose.yaml logs --tail 50 relay proxy` shows startup and proxy diagnostics. The relay exposes aggregate counters through the `SoundRelay.Server` .NET meter.

For an upgrade, keep the previous source bundle, its image tag, your private environment file, and the Caddy volumes. Build the new source with the same Compose project name. Verify the health URL and a full publish/listen/stop cycle. For rollback, start the prior Compose bundle with the same environment and volumes. A relay restart interrupts active audio, and the desktop retries its existing invite for up to 45 seconds while it remains open.

### Run the server directly

1. Publish the server with the .NET 10 SDK. Install the .NET 10 ASP.NET Core runtime on the server and run `dotnet SoundRelay.Server.dll`.

   ```powershell
   dotnet publish SoundRelay.Server -c Release -o relay-publish
   ```

2. Give the server and desktop app the same random 64-character hexadecimal token. Use `SOUND_RELAY_HOSTED_TOKEN` in their process environments, or use `SOUND_RELAY_HOSTED_TOKEN_FILE` on the server to read the value from a secret manager's mounted file. Keep it private and rotate it if disclosed.
3. Run the server behind an HTTPS reverse proxy with a trusted certificate and WebSocket forwarding, or configure trusted HTTPS in Kestrel. With a proxy on the same machine, bind Kestrel to loopback using `ASPNETCORE_URLS=http://127.0.0.1:43880`. Preserve request paths and disable caching for the relay origin.
4. Set `SOUND_RELAY_HOSTED_URL` to the relay's HTTPS origin before launching the desktop app. The server must be reachable by the host and listeners. Leave `SOUND_RELAY_PUBLIC_URL` unset in this mode.

Use a browser that supports Opus through WebCodecs and AudioWorklet. The server bounds room count, listeners, queued packets, and publishing rate. Sessions live in memory and the desktop retries the same room for up to 45 seconds after losing its uplink. A clean stop revokes the room and leaves a status response for up to five minutes on that instance, allowing a disconnected listener to recognize that the room ended.

### Scale out rooms or run a large broadcast

- **Many small rooms.** Give each relay instance its own HTTPS hostname and configure `SOUND_RELAY_HOSTED_URLS` on publishing desktops as a comma-separated list of those origins. Use the same private publishing token across the pool. Unset `SOUND_RELAY_HOSTED_URL` and `SOUND_RELAY_PUBLIC_URL` when using the pool. The desktop picks a relay for each new share and tries the other relays if startup fails. Its link and reconnects stay on the chosen relay. A restarted relay can accept the same room once the publisher reconnects. Keep one instance per hostname because room state is local to that instance.
- **One large broadcast.** Use a dedicated hosted relay. For a 2,400-listener staging target, set `SOUND_RELAY_MAX_ROOMS=1`, `SOUND_RELAY_MAX_LISTENERS_PER_ROOM=2400`, and `SOUND_RELAY_MAX_LISTENERS=2400` in the service environment or Compose `.env`. This allows one publisher to send an encrypted stream once to the relay, which fans it out to the audience. At 160 kbps, 2,000 listeners need about 320 Mbps of outbound audio before TLS and network overhead. Budget for headroom and test with the intended hosting provider.

The server limits accept 1–512 rooms, 1–4,096 listeners per room, and 1–8,192 listeners overall. The overall limit must be at least the per-room limit. These are configuration bounds. The capacity a deployment can sustain depends on network throughput, CPU, proxy settings, and connection patterns.

Run the local load check from the source directory with the .NET 10 SDK. Both scenarios stream for one minute and force a simultaneous listener reconnect at the halfway point.

```powershell
dotnet build SoundRelay.Server -c Release
dotnet run --file eng/RelayLoad.cs -- SoundRelay.Server/bin/Release/net10.0/SoundRelay.Server.dll 1 2400
dotnet run --file eng/RelayLoad.cs -- SoundRelay.Server/bin/Release/net10.0/SoundRelay.Server.dll 300 8
```

## Connection diagnostics

The Windows ETW provider `SoundRelay-Connection` reports link startup time, route, and provider failures. In the listener console, `soundRelayDiagnostics()` returns the codec, time to first audio, most recent reconnect time, and audio-buffer underruns. The server meter reports active rooms, listeners, rejected connections, and dropped frames. These diagnostics contain numerical measurements and status values. Invite URLs and passwords are excluded.
