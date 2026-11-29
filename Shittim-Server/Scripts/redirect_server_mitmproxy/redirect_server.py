import gzip
import json
import os
import random
import socket
import struct
import time
import datetime
from pathlib import Path
from mitmproxy import http, ctx

# Logs every request the game makes, regardless of host or disposition.
# Serilog only sees what reaches the loopback server, so this is the only way to observe requests that go out to real Nexon hosts over the WireGuard tunnel.
RLOG_PATH = Path(
    os.environ.get("SHITTIM_REDIRECT_LOG")
    or Path(__file__).resolve().parents[2] / "redirect_requests.log"
)

def rlog(msg: str) -> None:
    try:
        ts = datetime.datetime.now().strftime("%H:%M:%S.%f")[:-3]
        with RLOG_PATH.open("a", encoding="utf-8") as f:
            f.write(f"{ts} {msg}\n")
    except Exception:
        pass

def get_local_ip():
    try:
        # Create a socket that connects to an external server (doesn't actually send data)
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.connect(("8.8.8.8", 80))
        local_ip = s.getsockname()[0]
        s.close()
        return local_ip
    except Exception:
        return "127.0.0.1"  # Fallback to localhost if detection fails

SERVER_PORT = 5000
GATEWAY_PORT = 5100
IRC_PORT = 6667
NGS_PROBE_PORT = 58880
X_INIT_RESPONSE_PATH = Path(__file__).with_name("ngs_x_init_response.bin")
NGS_PASSTHROUGH = os.environ.get("SHITTIM_NGS_PASSTHROUGH") == "1"
OFFLINE_MODE = os.environ.get("SHITTIM_OFFLINE_MODE") == "1"
# Reverse loopback mode (hosts -> 127.0.0.2 -> mitmproxy reverse listeners -> 127.0.0.3:5000/5100)
# bypasses WinDivert / windows-redirector.exe completely so VPN/TUN adapters (e.g. FlClash) never stall TCP SYN.
# 127.0.0.3 targets the same local Shittim-Server (bound to 0.0.0.0) without triggering mitmproxy's self-loop guard.
REVERSE_MODE = os.environ.get("SHITTIM_REVERSE_MODE") == "1" or OFFLINE_MODE
SERVER_HOST = "127.0.0.3" if REVERSE_MODE else "127.0.0.1"
NGS_HOSTS = [
    'x-init.ngs.nexon.com',
    'x-phaethon.ngs.nexon.com',
    'x-csauth.ngs.nexon.com'
]

# Cache of real upstream IPs resolved via direct UDP DNS (bypassing Windows hosts) for reverse-mode CDN passthrough
_REAL_DNS_CACHE: dict[str, tuple[str, float]] = {}
_IP_TO_SNI: dict[str, str] = {}
_UPSTREAM_DNS_SERVERS = ("223.5.5.5", "119.29.29.29", "1.1.1.1", "8.8.8.8")

def _encode_dns_name(host: str) -> bytes:
    parts = [p.encode("ascii") for p in host.strip(".").split(".") if p]
    return b"".join(bytes([len(p)]) + p for p in parts) + b"\x00"

def _skip_dns_name(buf: bytes, offset: int) -> int:
    while offset < len(buf):
        length = buf[offset]
        if length == 0:
            return offset + 1
        if (length & 0xC0) == 0xC0:
            return offset + 2
        offset += 1 + length
    return len(buf)

def resolve_real_ipv4(host: str) -> str | None:
    now = time.monotonic()
    cached = _REAL_DNS_CACHE.get(host)
    if cached and cached[1] > now:
        return cached[0]

    txid = random.randint(1, 65534)
    qname = _encode_dns_name(host)
    query = struct.pack("!HHHHHH", txid, 0x0100, 1, 0, 0, 0) + qname + struct.pack("!HH", 1, 1)

    for dns_ip in _UPSTREAM_DNS_SERVERS:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.settimeout(1.5)
        try:
            s.sendto(query, (dns_ip, 53))
            resp, _ = s.recvfrom(1500)
            if len(resp) < 12:
                continue
            r_txid, _, qdcount, ancount, _, _ = struct.unpack("!HHHHHH", resp[:12])
            if r_txid != txid or ancount == 0:
                continue
            off = 12
            for _ in range(qdcount):
                off = _skip_dns_name(resp, off) + 4
            for _ in range(ancount):
                off = _skip_dns_name(resp, off)
                if off + 10 > len(resp):
                    break
                rtype, rclass, ttl, rdlen = struct.unpack("!HHIH", resp[off:off + 10])
                off += 10
                if off + rdlen > len(resp):
                    break
                if rtype == 1 and rclass == 1 and rdlen == 4:
                    ip_str = socket.inet_ntoa(resp[off:off + 4])
                    if not ip_str.startswith("127.") and not ip_str.startswith("198.18."):
                        ttl_sec = max(30, min(ttl, 300))
                        _REAL_DNS_CACHE[host] = (ip_str, now + ttl_sec)
                        _IP_TO_SNI[ip_str] = host
                        return ip_str
                off += rdlen
        except Exception:
            continue
        finally:
            s.close()
    return None

def load(loader):
    rlog(f"==== redirect_server.py (re)loaded - reverse={REVERSE_MODE} offline={OFFLINE_MODE} server={SERVER_HOST} ====")
    if REVERSE_MODE:
        # a reverse listener only ever gets the connections the hosts file sends it, and an entry matching the rewrite target would tunnel the game's TLS straight into a plaintext port
        ctx.options.ignore_hosts = [f".*:{NGS_PROBE_PORT}"]
        return
    ctx.options.ignore_hosts = [
        f"{SERVER_HOST}:{SERVER_PORT}",
        f"{SERVER_HOST}:{GATEWAY_PORT}",
        f"{SERVER_HOST}:{IRC_PORT}",
        f".*:{NGS_PROBE_PORT}",
        # "gtable.inface.nexon.com",
        # "public.api.nexon.com",
        # "signin.nexon.com",
        # "toy.log.nexon.io"
    ]

def server_connect(data) -> None:
    if not REVERSE_MODE:
        return
    addr = getattr(data.server, "address", None)
    if addr and addr[0] in _IP_TO_SNI:
        data.server.sni = _IP_TO_SNI[addr[0]]

def running():
    rlog("==== mitmproxy running() ready ====")
    print("[MITM_READY]", flush=True)

print(f"Using IP Address: {SERVER_HOST}:{SERVER_PORT} (reverse={REVERSE_MODE}, offline={OFFLINE_MODE})")
print(f"Using IRC Address: {SERVER_HOST}:{IRC_PORT}")
print(f"NGS passthrough: {'enabled' if NGS_PASSTHROUGH else 'disabled'}")
print("If this is incorrect, please run the server setup manually")

REWRITE_HOST_LIST = [
    'd2vaidpni345rp.cloudfront.net',
    'nxm-eu-bagl.nexon.com',
    'nxm-ios-bagl.nexon.com',
    'nxm-kr-bagl.nexon.com',
    'nxm-tw-bagl.nexon.com',
    'nxm-th-bagl.nexon.com',
    'nxm-or-bagl.nexon.com',

    # Accounts / Auth / SDK backends
    'public.api.nexon.com',
    'sandbox.api.nexon.com',
    'signin.nexon.com',
    'pre-signin.nexon.com',
    'test-signin.nexon.com',
    'dev-signin.nexon.com',

    # Other
    'psm-log.ngs.nexon.com',
    # Nexon config service (na_time_sync / na_grclist_query) - gamescale/Inface SDK init gates on this; must be served, not killed.
    'config.na.nexon.com',
    # GTable (all env variants)
    'gtable.inface.nexon.com',
    'test-gtable.inface.nexon.com',
    'dev-gtable.inface.nexon.com'
]

KILL_HOST_LIST = [
    'sdk-push.mp.nexon.com'
    # config.na.nexon.com: do NOT kill - the gamescale/Inface SDK gates its init on na_time_sync (config.na).
    # Killing it leaves the SDK uninitialized so the Bolt sign-in base URL is never set and /signInWithTicket.nx never fires.
    # Redirect it to our server (REWRITE_HOST_LIST) and serve the config endpoints instead.
]

PING_HOST_REDIRECT = [
    'toy.log.nexon.io',
    'x-phaethon.ngs.nexon.com',
    'x-csauth.ngs.nexon.com'
]

OTHER_KILL_HOST = [
    # Prohibited words (blacklist.csv, whitelist.csv) are served by ProhibitedWordController
]

def request_host(flow: http.HTTPFlow) -> str:
    host = flow.request.headers.get("Host") or flow.request.pretty_host or flow.request.host
    return host.split(":", 1)[0].lower()

def host_endswith(host: str, hosts: list[str]) -> bool:
    return any(host.endswith(item) for item in hosts)

def kill_or_stub(flow: http.HTTPFlow, status: int = 502) -> None:
    if REVERSE_MODE:
        # a kill drops the whole connection rather than the one request, and since every Nexon host resolves to the same loopback listener the client keep-alives unrelated requests onto that connection - the collateral then surfaces as a failure somewhere it was never asked for and the boot loops
        flow.response = http.Response.make(status, b"", {"Content-Type": "text/plain"})
    else:
        flow.kill()

def request(flow: http.HTTPFlow) -> None:
    host = request_host(flow)
    listen_port = flow.client_conn.sockname[1] if REVERSE_MODE and flow.client_conn and flow.client_conn.sockname else flow.request.port
    rlog(f"REQ  {flow.request.method:4} {flow.request.scheme}://{host}:{listen_port}{flow.request.path}")

    if '/gid/' in flow.request.path:
        print(f"[GTable] {flow.request.method} {host}{flow.request.path}")

    if NGS_PASSTHROUGH and host_endswith(host, NGS_HOSTS):
        print(f"[NGS passthrough] {flow.request.method} {host}{flow.request.path}")
        rlog(f"  -> NGS-PASSTHROUGH {host}")
        return

    if host_endswith(host, KILL_HOST_LIST):
        rlog(f"  -> KILL (host list) {host}")
        kill_or_stub(flow)
        return
    if any(flow.request.url.endswith(item) for item in OTHER_KILL_HOST):
        rlog(f"  -> KILL (url list) {flow.request.path}")
        # not an empty 200: the client reads the body as a password-protected zip and Unity hands back a null buffer for a zero-length response
        kill_or_stub(flow)
        return
    if host == 'bolo7yechd.execute-api.ap-northeast-1.amazonaws.com' and flow.request.path.startswith('/prod/crexception-prop'):
        flow.response = http.Response.make(
            200,
            b'{"propCheck": false, "period": 10, "ratio": 10}',
            {"Content-Type": "application/json"}
        )
        return
    if host == 'x-init.ngs.nexon.com' and flow.request.path == '/v1':
        body = X_INIT_RESPONSE_PATH.read_bytes() if X_INIT_RESPONSE_PATH.exists() else b""
        rlog(f"  -> STUB x-init.ngs /v1 ({len(body)} bytes)")
        flow.response = http.Response.make(
            200,
            body,
            {"Content-Type": "application/json", "CE": "G"}
        )
        return
    # gamescale platform config (pcc/gid/<id>.json). The game requests it over HTTP and the real host answers 301 -> HTTPS, which the game's gamescale client does NOT follow, so it never gets this config and the gamescale SDK init can stall the login.
    # Serve it directly.
    if host == 'platform.gamescale.nexon.com' and '/pcc/gid/' in flow.request.path:
        pcc = ('{"toy_service_id":2079,"arena_product_id":59754,"game_client_id":null,'
               '"portal_game_code":"1000158","krpc_game_code":74280,"jppc_game_code":null,'
               '"na_service_id":1050768977,"na_region_host":null,"krpc_service_code":null,'
               '"eve_gameinfo_id":null,"twitch_game_id":"1571205119","chzzk_game_id":"Blue_Archive",'
               '"project_id":"d8e6e343","guss_service_code":null,"guid":"guid","world_id":null,'
               '"gcid":null,"krpc_member_access_code":"2000088010","jppc_gm":null,'
               '"google_oauth_billing_client_redirect_uri":null,"krpc_product_type":null,'
               '"jppc_product_type":null,"coin_type":null,"alltem_code":"bluearchive","nisms_code":null,'
               '"nxshop_code":null,"google_oauth_billing_client_id":null,'
               '"google_oauth_billing_client_secret":null,"arena_service_code":null,'
               '"str_env_type":"LIVE","game_release_status":"released","nemo_service_id":null,'
               '"game_name_ko":"Blue Archive","game_name_en":"Blue Archive","gid":"2079",'
               '"last_modified":{"modify_date":"2026-02-26T10:07:48.478Z","admin_no":333},'
               '"krpc_alltem_code":"bluearchive",'
               '"created":{"create_date":"2021-10-28T07:35:22.366Z","admin_no":2}}').encode('utf-8')
        rlog(f"  -> SERVE gamescale pcc ({len(pcc)} bytes)")
        flow.response = http.Response.make(200, pcc, {"Content-Type": "application/json"})
        return
    # ToySteam reads is_free and price_overview out of this to work out the store currency before it asks Steam Inventory for item prices, and with nothing answering it the lobby comes up with "Failed to request prices".
    if host == 'store.steampowered.com' and flow.request.path.startswith('/api/appdetails'):
        appid = flow.request.query.get('appids', '3557620')
        details = ('{"' + appid + '":{"success":true,"data":{"type":"game","name":"Blue Archive",'
                   '"steam_appid":' + appid + ',"required_age":0,"is_free":true,'
                   '"developers":["NEXON Games"],"publishers":["NEXON Games"],'
                   '"platforms":{"windows":true,"mac":false,"linux":false},'
                   '"release_date":{"coming_soon":false,"date":"6 Nov, 2024"}}}}').encode('utf-8')
        rlog(f"  -> SERVE steam appdetails {appid} ({len(details)} bytes)")
        flow.response = http.Response.make(200, details, {"Content-Type": "application/json"})
        return
    if host_endswith(host, PING_HOST_REDIRECT):
        if host == 'toy.log.nexon.io' and flow.request.raw_content:
            try:
                raw = flow.request.raw_content
                if flow.request.headers.get("Content-Encoding", "").lower() == "gzip" or raw[:2] == b"\x1f\x8b":
                    raw = gzip.decompress(raw)
                body_preview = raw.decode("utf-8", errors="replace").replace("\r", " ").replace("\n", " ")[:600]
                rlog(f"  -> STUB empty-200 (ping redirect) {host} BODY={body_preview}")
            except Exception as ex:
                rlog(f"  -> STUB empty-200 (ping redirect) {host} BODY_ERR={ex}")
        else:
            rlog(f"  -> STUB empty-200 (ping redirect) {host}")
        flow.response = http.Response.make(
            200,
            b"",
            {"Content-Type": "text/plain"}
        )
        return
    if flow.request.url.endswith("client.all.secure"):
        rlog("  -> KILL client.all.secure")
        kill_or_stub(flow)
        return
    if flow.request.url.endswith("sdk-api/user-meta/last-login"):
        rlog("  -> KILL sdk-api/user-meta/last-login")
        kill_or_stub(flow)
        return
    # Redirect any connection on port 5100 (game gateway) to our local gateway, regardless of the destination host.
    # In reverse mode, inspect the listener port (client_conn.sockname[1]) so port-443 reverse requests do not false-match port 5000.
    is_gateway_port = (listen_port == GATEWAY_PORT) or (not REVERSE_MODE and flow.request.pretty_host and ':5100' in flow.request.pretty_host)
    if is_gateway_port:
        print(f"[Gateway Rewrite] {flow.request.method} {host}:{listen_port}{flow.request.path} -> {SERVER_HOST}:{GATEWAY_PORT}")
        rlog(f"  -> GATEWAY-REWRITE {host} -> {SERVER_HOST}:{GATEWAY_PORT}")
        flow.request.scheme = 'http'
        flow.request.host = SERVER_HOST
        flow.request.port = GATEWAY_PORT
        return

    # Redirect any connection on port 5000 (game API) to our local server.
    is_server_port = (listen_port == SERVER_PORT) or (not REVERSE_MODE and flow.request.pretty_host and ':5000' in flow.request.pretty_host)
    if is_server_port:
        print(f"[Game Server Rewrite] {flow.request.method} {host}:{listen_port}{flow.request.path} -> {SERVER_HOST}:{SERVER_PORT}")
        rlog(f"  -> SERVER-REWRITE {host} -> {SERVER_HOST}:{SERVER_PORT}")
        flow.request.scheme = 'http'
        flow.request.host = SERVER_HOST
        flow.request.port = SERVER_PORT
        return

    if host_endswith(host, REWRITE_HOST_LIST):
        # For CloudFront (d2vaidpni345rp.cloudfront.net), only redirect server config paths.
        # Asset bundle / catalog downloads from CloudFront must go to the real CDN.
        if host == 'd2vaidpni345rp.cloudfront.net':
            is_server_config = '/server_config/' in flow.request.path or (
                flow.request.path.endswith('.json') and '_Live' in flow.request.path
            )
            if not is_server_config:
                if OFFLINE_MODE:
                    rlog(f"  -> OFFLINE-STUB cloudfront {flow.request.path}")
                    kill_or_stub(flow)
                    return
                if REVERSE_MODE:
                    real_ip = resolve_real_ipv4(host)
                    if real_ip:
                        rlog(f"  -> CLOUDFRONT-PASSTHROUGH-REV {real_ip} {flow.request.path}")
                        flow.request.scheme = 'https'
                        flow.request.host = real_ip
                        flow.request.port = 443
                        flow.request.headers["Host"] = host
                        return
                    rlog(f"  -> CLOUDFRONT-PASSTHROUGH-DNS-FAIL {flow.request.path}")
                    kill_or_stub(flow)
                    return
                rlog(f"  -> CLOUDFRONT-PASSTHROUGH {flow.request.path}")
                return
        print(f"[Rewrite] {flow.request.method} {host}{flow.request.path} -> {SERVER_HOST}:{SERVER_PORT}")
        rlog(f"  -> REWRITE {host} -> {SERVER_HOST}:{SERVER_PORT}")
        flow.request.scheme = 'http'
        flow.request.host = SERVER_HOST
        flow.request.port = SERVER_PORT
        return

    if OFFLINE_MODE:
        # with no route out, letting this through just means waiting for the connect to time out. answer it now so the log names every host that still wants the internet.
        rlog(f"  -> OFFLINE-STUB {host}{flow.request.path}")
        flow.response = http.Response.make(502, b"", {"Content-Type": "text/plain"})
        return

    if REVERSE_MODE:
        real_ip = resolve_real_ipv4(host)
        if real_ip:
            rlog(f"  -> FORWARD-REAL-REV {host} ({real_ip}){flow.request.path}")
            flow.request.scheme = 'https' if listen_port == 443 else 'http'
            flow.request.host = real_ip
            flow.request.port = listen_port
            flow.request.headers["Host"] = host
            return
        rlog(f"  -> REVERSE-UNRESOLVED {host}{flow.request.path}")
        flow.response = http.Response.make(502, b"", {"Content-Type": "text/plain"})
        return

    # No rule matched: mitmproxy forwards this to the REAL host over the tunnel.
    rlog(f"  -> FORWARD-REAL {host}{flow.request.path}")

def responseheaders(flow: http.HTTPFlow) -> None:
    # streaming has to be decided here - by the response hook the body is already buffered and setting stream does nothing. Local server traffic stays buffered so its bodies are still readable in the web ui; everything real (cdn bundles, telemetry) streams through untouched, otherwise hours of play balloon the flow store by the full size of every asset the game pulls.
    if flow.request.host != SERVER_HOST and flow.response.raw_content is None:
        flow.response.stream = True

def tls_failed_client(data) -> None:
    try:
        sni = getattr(data.context.client, "sni", None)
        addr = getattr(data.context.server, "address", None)
        err = getattr(data.context.client, "error", None)
        rlog(f"TLS_FAIL_CLIENT sni={sni} server={addr} err={err}")
    except Exception as ex:
        rlog(f"TLS_FAIL_CLIENT (inspect err: {ex})")

def error(flow: http.HTTPFlow) -> None:
    rlog(f"ERR  {flow.request.method:4} {flow.request.scheme}://{flow.request.pretty_host}:{flow.request.port}{flow.request.path} -> {flow.error}")

def response(flow: http.HTTPFlow) -> None:
    rlog(f"RESP {flow.request.method:4} {flow.request.pretty_host}:{flow.request.port}{flow.request.path} -> {flow.response.status_code}")
    # mitmweb keeps every flow for its ui and never evicts, so a long session still creeps by flow metadata alone
    view = ctx.master.addons.get("view")
    if view is not None and len(view) > 5000:
        rlog(f"flow store at {len(view)} entries - clearing to keep memory bounded")
        view.clear()
    # if flow.request.url.endswith('/api/gateway'):
    #     try:
    #         req = flow.request.raw_content
    #         res = json.loads(flow.response.text)
    #         protocol = res['protocol']

    #         mx_end = req.rfind(b'\r\n', 0, len(req) - 1)
    #         mx_start = req.rfind(b'\r\n\r\n')
    #         req_mx = req[mx_start + 4:mx_end]
    #         req_bytes = req_mx[12:]
    #         req_bytes = bytearray([x ^ 0xD9 for x in req_bytes])
    #         req_bytes = gzip.decompress(req_bytes)
    #         print(f'Protocol: {protocol}')
    #         print(f'[OUT]->{json.loads(req_bytes)}')
    #         print(f'[IN]<--{json.loads(res["packet"])}')
    #         print('')
    #     except Exception as e:
    #         print('Failed to dump packet', e)
    #     return
