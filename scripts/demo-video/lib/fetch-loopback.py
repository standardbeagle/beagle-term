# Fetch a loopback URL from inside the demo stack and print: status, content type, body (base64).
# lib/stack.mjs bridgeLoopback uses it: in the container only the frontend port is published, so a
# page that loads from the backend's own loopback servers (the image viewer's file URL, a browser
# panel's proxy) is fetched here and handed to the recording browser.
import base64, sys, urllib.error, urllib.request
try:
    r = urllib.request.urlopen(urllib.request.Request(sys.argv[1]), timeout=20)
    status, ctype, body = r.status, r.headers.get('Content-Type', ''), r.read()
except urllib.error.HTTPError as e:
    status, ctype, body = e.code, e.headers.get('Content-Type', ''), e.read()
print(status); print(ctype); print(base64.b64encode(body).decode())
