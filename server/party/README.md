# Vexel party server

Tells Vexel friends who's online and passes encrypted invites between them. Voice and video never go through it.

**It stores nothing.** No database, no files, no log of who connects; what it holds is in memory and gone when you
disconnect. It's never told names, games or account sign-ins, and can't read messages: they're encrypted between devices.
While you're connected it necessarily knows your internet address, your public key, the codes of the friends you allow,
and which of them you message and when.

## Run it

A Linux server with Docker, ports 80 and 443 open, and a domain name pointing at it:

```
echo "PARTY_HOST=party.example.com" > .env
docker compose up -d --build
curl https://party.example.com/healthz     # ok
```

Already have a web server on 443? Run only the `party` container with a port published to 127.0.0.1, and proxy
`/party` (a WebSocket) to it. Set `TRUST_PROXY=1` only if the proxy sets `X-Forwarded-For` itself, and turn off its access log.

Without Docker: `CGO_ENABLED=0 GOOS=linux GOARCH=amd64 go build -o party .` gives one file to copy across.

Or behind a Cloudflare tunnel, without Docker, root or open ports: `vexel-party.service` and `vexel-party-tunnel.service`
are systemd user services for `~/vexel-party` (the server, `cloudflared`, `env` and a `tunnel-token` file only you can read).

Tests: `go test -race ./...`
