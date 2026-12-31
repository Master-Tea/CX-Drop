"""Optional independent AirDrop-for-Everything receiver, loopback only."""
import http.server
import os
import pathlib
import plistlib
import ssl
import subprocess
import sys
import tempfile
import threading

sys.path.insert(0, os.path.join(os.environ['CX_AIRDROP_ROOT'], 'prototype'))
from airdrop_everything import server

mode, dest = sys.argv[1:]
expected = ['照片 你好.bin'] + (['empty.txt'] if mode == 'multi' else [])
accepted = []
uploaded = []


def ask(request):
    assert request['SenderComputerName'] == '测试手机'
    assert request['TransferType'] == {'files': {}}
    assert 'SenderRecordData' not in request
    assert [item['FileName'] for item in request['Files']] == expected
    assert [item['FileBomPath'] for item in request['Files']] == ['./' + n for n in expected]
    assert request['Files'][0]['FileSize'] == 3 * 1024 * 1024 + 19
    accepted.append(request['TransferID']['id'])
    return mode != 'decline'


config = dict(name='测试 Mac', model='Mac', visibility='everyone', dest=dest,
              max_receive_percent=50, upload_slots=threading.Semaphore(1),
              on_ask=ask, on_upload=lambda transfer, paths: uploaded.append(transfer))


class Receiver(server.make_handler(config)):
    def handle_discover(self, body):
        assert list(plistlib.loads(body)) == ['DeviceSupportFlags']
        super().handle_discover(body)

    def handle_upload(self):
        assert mode != 'decline' and accepted == [self.headers['TransferID']]
        assert int(self.headers['TotalBytes']) == 3 * 1024 * 1024 + 19
        super().handle_upload()


def load_cert(tls, folder):
    cert = os.path.join(folder, 'cert.pem')
    key = os.path.join(folder, 'key.pem')
    subprocess.run([os.environ.get('CX_OPENSSL', 'openssl'), 'req', '-new', '-x509',
                    '-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:P-256', '-nodes',
                    '-subj', '/CN=Loopback', '-days', '1', '-keyout', key, '-out', cert],
                   check=True, stderr=subprocess.DEVNULL)
    tls.load_cert_chain(cert, key)


class Listener(http.server.HTTPServer):
    def handle_error(self, request, client_address):
        if mode != 'changed' or not isinstance(sys.exc_info()[1], server.HandshakeFailed):
            super().handle_error(request, client_address)


with tempfile.TemporaryDirectory() as folder, Listener(('127.0.0.1', 0), Receiver) as listener:
    listener.timeout = 15
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    load_cert(tls, folder)
    listener.socket = tls.wrap_socket(listener.socket, server_side=True, do_handshake_on_connect=False)
    print(listener.server_port, flush=True)
    listener.handle_request()  # /Discover
    if mode == 'changed':
        load_cert(tls, folder)
    listener.handle_request()  # /Ask then /Upload on the same connection
    if mode == 'changed':
        assert not accepted and not uploaded
    else:
        assert len(accepted) == 1 and uploaded == ([] if mode == 'decline' else accepted)
    assert sorted(p.name for p in pathlib.Path(dest).iterdir()) == (sorted(expected) if uploaded else [])
