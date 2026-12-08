# Bohm company server — one-page setup

To use Bohm applications together with colleagues on the same company network, put this on one server. It is the same
runtime that runs in Bohm on people's computers, and **needs no internet**. Colleagues open shared applications in a
browser, with nothing to install. (Korean: [README.ko.md](README.ko.md).)

**You need**: a company server running Docker (Linux, x64 or arm64), the file `bohm-server-<version>-<amd64|arm64>.tar`
(from the [Bohm releases](https://github.com/iyulab/bohm-releases/releases/latest), with the same version as your
Bohm; check it against the `.sha256` beside it), and (recommended) your organization's certificate and key (PEM).

1. **Load the image**: `docker load -i bohm-server-<version>-amd64.tar`
2. **Start it** — it starts again by itself when the server restarts; data stays in the named volume `bohm-data`:
   `docker run -d --name bohm --restart unless-stopped -p 8443:8443 -v bohm-data:/data -e BOHM_SERVER_NAME="Our company server" bohm-server:<version>`
3. **Certificate (recommended)** — without one it is served over HTTP, which browsers call not secure and limit. Mount a
   folder holding `server.crt` and `server.key` (PEM) at `/certs` (add `-v /path/certs:/certs:ro`) and start it again.
4. **Firewall** — open **only port 8443** of this server, from the company network. The server opens no connection to the outside.
5. **Open the administration page** — `docker logs bohm` shows the administration address; replace `<this server's address>`
   with the server's address on the company network. Keep that address to yourself.
6. **Hand out the connection code** — «Copy» on the administration page copies the code and the server address together.
   Whoever will share applications pastes it into Bohm › Settings › General › Company server and writes their name.
   A code works for 24 hours.

To build the image yourself: `./build-image.sh <version> [amd64|arm64]`.
