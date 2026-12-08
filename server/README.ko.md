# Bohm 회사 서버 — 안내 한 장

같은 사내망의 동료와 Bohm 앱을 함께 쓰려면 서버 한 대에 이것을 놓습니다. 사람들의 PC 에서 도는 Bohm 과 같은 런타임이고, **인터넷이 필요 없습니다.** 동료는 아무것도 설치하지 않고 브라우저로 엽니다.

**필요한 것**: Docker 가 도는 사내 서버(Linux · x64 또는 arm64) 한 대 · 파일 `bohm-server-<판>-<amd64|arm64>.tar`([Bohm 릴리스](https://github.com/iyulab/bohm-releases/releases/latest)에서 내 Bohm 과 같은 판으로 받고, 옆의 `.sha256` 으로 확인) · (권장) 회사 인증서와 키(PEM).

1. **이미지 들이기** — 받은 파일을 서버에 옮기고:
   ```
   docker load -i bohm-server-<판>-amd64.tar
   ```
2. **켜기** — 서버가 다시 켜져도 저절로 시작하고, 데이터는 이름 있는 볼륨 `bohm-data` 에 남습니다:
   ```
   docker run -d --name bohm --restart unless-stopped -p 8443:8443 -v bohm-data:/data -e BOHM_SERVER_NAME="우리 회사 서버" bohm-server:<판>
   ```
3. **회사 인증서(권장)** — 인증서가 없으면 HTTP 로 열려 브라우저가 «안전하지 않음»으로 보이고 일부 기능을 끕니다. 인증서 `server.crt` 와 키 `server.key`(PEM)가 든 폴더를 붙여 다시 켭니다:
   ```
   docker rm -f bohm
   docker run -d --name bohm --restart unless-stopped -p 8443:8443 -v bohm-data:/data -v /경로/certs:/certs:ro -e BOHM_SERVER_NAME="우리 회사 서버" bohm-server:<판>
   ```
4. **방화벽** — 이 서버의 **8443 하나만**, 사내망 주소에서만 엽니다. 서버가 밖으로 낼 연결은 없습니다(나가는 규칙이 필요 없음).
5. **관리 화면 열기** — 서버가 켜질 때 알린 «관리 주소»를 사내망의 브라우저로 엽니다:
   ```
   docker logs bohm
   ```
   `Administration address … http(s)://<this server's address>:8443/#…` 줄에서 `<this server's address>` 를 이 서버의 사내 주소(또는 이름)로 바꿔 엽니다. 이 주소는 관리자만 씁니다 — 남에게 건네지 마세요.
6. **연결 코드 건네기** — 관리 화면의 «복사»는 연결 코드와 서버 주소를 함께 담습니다. 앱을 올릴 사람에게 건네면, 그 사람이 Bohm **설정 › 일반 › 회사 서버**에 붙여 넣고 이름을 적습니다. 코드는 24 시간 동안 쓸 수 있습니다(«새 코드»로 바꿀 수 있음).

**확인**: 관리 화면 «연결한 사람»에 이름이 보이면 끝입니다. 서버를 재시작해도 Bohm 은 사람 손 없이 다시 연결됩니다.

**지우기**: `docker rm -f bohm` 은 서버만 끕니다 — 데이터(`bohm-data` 볼륨)는 남습니다. 데이터까지 지우려면 `docker volume rm bohm-data`.
