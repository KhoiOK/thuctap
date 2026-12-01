import requests, json, sys

r = requests.post(
    "http://127.0.0.1:8100/ocr/identity-document",
    files={
        "front": open("real/front.jpg", "rb"),
        "back": open("real/back.jpg", "rb"),
    },
    data={"documentType": "CCCD"},
    timeout=120,
)
print("status", r.status_code)
body = r.json()
print("stageTimingsMs:")
for k, v in body.get("stageTimingsMs", {}).items():
    print("   %-20s %5d ms" % (k, v))
print("processingTimeMs", body.get("processingTimeMs"))
print("fieldsFound", len(body.get("fields", {})))
print("warnings", len(body.get("warnings", [])))
