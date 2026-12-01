import requests, time, sys

port = sys.argv[1]
t0 = time.time()
ready_at = None
while time.time() - t0 < 150:
    try:
        r = requests.get("http://127.0.0.1:%s/health" % port, timeout=3)
        if r.status_code == 200 and '"modelsLoaded":true' in r.text:
            ready_at = time.time() - t0
            break
    except Exception:
        pass
    time.sleep(0.3)

if ready_at is None:
    print("NOT READY in 150s")
    sys.exit(1)

print("ENGINE READY after %.1fs" % ready_at)

t1 = time.time()
r = requests.post(
    "http://127.0.0.1:%s/ocr/identity-document" % port,
    files={"front": open("real/front.jpg", "rb")},
    data={"documentType": "CCCD"},
    timeout=120,
)
print("FIRST REQUEST status=%s total=%.0fms" % (r.status_code, (time.time() - t1) * 1000))
print("stageTimingsMs=%s" % r.json().get("stageTimingsMs"))
