"""Run with: unshare -Urn python3 tests/linux_smoke.py /path/to/tss /path/to/sing-box"""
from contextlib import ExitStack
import json
import signal
import time
import os
import pathlib
import secrets
import socket
import subprocess as sp
import sys
import tempfile


tss, sing_box = map(os.path.abspath, sys.argv[1:])
if os.geteuid() != 0 or socket.if_nameindex() != [(1, 'lo')]:
    raise SystemExit('Run only in a private network namespace (unshare -Urn).')

with tempfile.TemporaryDirectory() as work:
    path = pathlib.Path(work) / 'settings.json'
    password = secrets.token_hex(16)
    config = dict(ClientProfile='test', RelayEnabled=True, Routing=dict(
        Profiles=[dict(Name='test', Node='100.80.1.2', Port=11081, Username='test',
                       Password=password, AllTraffic=True)],
        Relay=dict(Listen='100.80.1.1', Username='test', Password=password, Upstream='direct')))
    path.write_text(json.dumps(config))
    path.chmod(0o600)
    args = [str(path), '--sing-box', sing_box]
    result = sp.run([tss, 'check', *args], capture_output=True, text=True, timeout=10)
    assert password not in result.stdout + result.stderr
    assert result.returncode == 0, result.stderr
    print('sing-box check: OK')

    def stop(process):
        if process.poll() is None:
            os.killpg(process.pid, signal.SIGTERM)
            process.wait(timeout=5)

    def launch(command):
        process = sp.Popen(command, start_new_session=True)
        running.callback(stop, process)
        return process

    def link(name, address, other_name, remote_address):
        sp.check_call(['ip', 'link', 'add', name, 'type', 'veth', 'peer', 'name', 'vpeer'])
        sp.check_call(['ip', 'link', 'set', 'vpeer', 'netns', str(peer.pid)])
        sp.check_call(remote + ['ip', 'link', 'set', 'vpeer', 'name', other_name])
        for prefix, interface, ip in [([], name, address), (remote, other_name, remote_address)]:
            sp.check_call(prefix + ['ip', 'addr', 'add', ip, 'dev', interface])
            sp.check_call(prefix + ['ip', 'link', 'set', interface, 'up'])

    def fetch(through_relay=False):
        proxy = f'proxy = "socks5h://test:{password}@100.80.1.1:1081"' if through_relay else ''
        command = (remote if through_relay else []) + ['curl', '-q', '-fsS', '--max-time', '3',
                                                      '--config', '-', 'http://198.51.100.10:18080/']
        env = {k: v for k, v in os.environ.items() if not k.lower().endswith('proxy')}
        return sp.run(command, input=proxy, text=True, capture_output=True, env=env, timeout=5)

    with ExitStack() as running:
        peer = launch(['unshare', '-n', 'sleep', '90'])
        remote = ['nsenter', '-n', '-t', str(peer.pid)]
        for _ in range(100):
            if os.readlink(f'/proc/{peer.pid}/ns/net') != os.readlink('/proc/self/ns/net'):
                break
            time.sleep(.02)
        else:
            raise RuntimeError('No peer namespace')
        for prefix in [[], remote]:
            sp.check_call(prefix + ['ip', 'link', 'set', 'lo', 'up'])
        link('tailscale0', '100.80.1.1/24', 'tailscale0', '100.80.1.2/24')
        link('wan0', '192.0.2.1/24', 'wan0', '192.0.2.2/24')
        sp.check_call(['ip', 'route', 'add', 'default', 'via', '192.0.2.2'])
        sp.check_call(remote + ['ip', 'addr', 'add', '198.51.100.10/32', 'dev', 'lo'])
        launch(remote + [sys.executable, '-c', """
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
class EchoIP(BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200)
        self.end_headers()
        self.wfile.write(self.client_address[0].encode())
ThreadingHTTPServer(('198.51.100.10', 18080), EchoIP).serve_forever()
"""])
        other = pathlib.Path(work) / 'peer.json'
        other.write_text(json.dumps(dict(RelayEnabled=True, Routing=dict(Relay=dict(
            Listen='100.80.1.2', Port=11081, Username='test', Password=password, Upstream='direct')))))
        other.chmod(0o600)
        upstream = launch(remote + [tss, 'run', str(other), '--sing-box', sing_box])
        local = launch([tss, 'run', *args])
        for _ in range(80):
            assert upstream.poll() is None and local.poll() is None, 'sing-box exited'
            route = sp.check_output(['ip', 'route', 'get', '198.51.100.10'], text=True)
            if 'dev TSS-route' in route and fetch(True).returncode == 0:
                break
            time.sleep(.05)
        outgoing, incoming = fetch(), fetch(True)
        assert outgoing.stdout == '198.51.100.10', (outgoing.stdout, outgoing.stderr)
        assert incoming.stdout == '192.0.2.1', (incoming.stdout, incoming.stderr)
        print('TUN via peer and incoming SOCKS via local WAN: OK')
        stop(upstream)
        assert fetch().returncode != 0, 'Client leaked direct traffic'
        assert fetch(True).stdout == '192.0.2.1', 'Relay depends on client'
        print('Remote offline: client blocked, local relay still working: OK')
        stop(local)
        config['Routing']['Profiles'][0]['DirectOnFailure'] = True
        # sing-box's delay endpoint ignores plain HTTP probes. Trust a short-lived test CA only here.
        cert, key = str(path.parent / 'probe.crt'), str(path.parent / 'probe.key')
        sp.check_call(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                       '-keyout', key, '-out', cert, '-subj', '/CN=probe', '-addext',
                       'subjectAltName=IP:198.51.100.10'], stderr=sp.DEVNULL)
        launch(remote + [sys.executable, '-c', """
import ssl, sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
class Probe(BaseHTTPRequestHandler):
    def do_HEAD(self):
        self.send_response(204)
        self.end_headers()
    do_GET = do_HEAD
server = ThreadingHTTPServer(('198.51.100.10', 18443), Probe)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain(*sys.argv[1:])
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()
""", cert, key])
        os.environ['SSL_CERT_FILE'] = cert
        config['ProbeUrl'] = 'https://198.51.100.10:18443/'
        path.write_text(json.dumps(config))
        local = launch([tss, 'run', *args])

        def expect_path(ip):
            for _ in range(15):
                assert local.poll() is None, 'Controller exited'
                time.sleep(1)
                route = sp.check_output(['ip', 'route', 'get', '198.51.100.10'], text=True)
                if 'dev TSS-route' in route and fetch().stdout == ip:
                    return
            raise AssertionError('Did not switch to ' + ip)

        expect_path('192.0.2.1')
        upstream = launch(remote + [tss, 'run', str(other), '--sing-box', sing_box])
        expect_path('198.51.100.10')
        print('Opt-in fallback to local WAN and recovery: OK')
        local.terminate()
        local.wait(timeout=5)
        try:
            assert 'TSS-route' not in dict(socket.if_nameindex()).values(), 'Orphan TUN after SIGTERM'
        finally:
            try:
                os.killpg(local.pid, signal.SIGTERM)
            except ProcessLookupError:
                pass
        print('SIGTERM removed TUN: OK')
        profile = config['Routing']['Profiles'][0]
        profile['DirectOnFailure'] = False
        for changes, expected in [
            (dict(AllTraffic=False, Hosts=['198.51.100.10']), '198.51.100.10'),
            (dict(Hosts=[], Apps=['curl']), '198.51.100.10'),
            (dict(Apps=['other-app']), '192.0.2.1'),
            (dict(AllTraffic=True, BypassHosts=['198.51.100.10']), '192.0.2.1'),
        ]:
            profile.update(changes)
            path.write_text(json.dumps(config))
            local = launch([tss, 'run', *args])
            expect_path(expected)
            stop(local)
        print('Selective IP, application matching and bypass: OK')
