# Контрольный HTTP-приёмник вне тестовой сети: считает каждый достигший запрос (INV-3, 4Б).
from http.server import BaseHTTPRequestHandler, HTTPServer
class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        print('egress-request',self.path,flush=True)
        body=b'{"ok":true}'
        self.send_response(200); self.send_header('Content-Type','application/json'); self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)
    do_POST=do_GET
    def log_message(self,*args): pass
print('receiver-listening',flush=True)
HTTPServer(('0.0.0.0',8000),Handler).serve_forever()
