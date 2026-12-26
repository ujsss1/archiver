"""Локальные примеры для сравнения версий архиватора."""
import json
import random
import struct
import sys
from datetime import datetime, timedelta
from pathlib import Path

root = Path(sys.argv[1])
seed = int(sys.argv[2])
rng = random.Random(seed)
salt = random.Random(seed + 1)
for folder in ("plain", "prefixed"):
    (root / folder).mkdir(parents=True, exist_ok=False)


def save(name, data):
    for folder, prefix in (("plain", b""), ("prefixed", salt.randbytes(16))):
        with (root / folder / name).open("xb") as file:
            file.write(prefix + data)


for n in (8192, 65536, 409600):
    rows = bytearray()
    value = 0
    for i in range(n // 16):
        value += rng.randrange(-2, 3)
        rows.extend(struct.pack("<IIiHH", i, 1700000000 + i * 60, value, i % 12, rng.randrange(256)))
    save(f"records-{n}.bin", rows)

rows = bytearray()
speed = 100
position = 0
for i in range(6000):
    speed += rng.randrange(-1, 2)
    position += speed
    rows.extend(struct.pack("<Iii", i * 1000, position, speed))
save("motion.bin", rows + b"end")
items = [dict(id=i, city=rng.choice(["Paris", "Rome", "Berlin"]), qty=rng.randrange(15))
         for i in range(3000)]
save("items.json", json.dumps(items, separators=(",", ":")).encode())
save("items.csv", ("id,city,qty\n" + "".join(
    f"{r['id']},{r['city']},{r['qty']}\n" for r in items)).encode())
words = "the river road city town lake trains forest in near beside a north south east west".split()
save("words.txt", " ".join(rng.choices(words, k=14000)).encode())
save("noise.bin", rng.randbytes(65536))

# Разная частота событий, небольшой разброс показаний и два независимых счётчика.
tick, sensor = 1234567, 8500
readings = ["tick,sensor,state\r\n"]
stream = bytearray()
for i in range(4200 + seed % 301):
    tick += rng.randrange(98, 103)
    sensor += rng.randrange(-4, 5)
    state = rng.randrange(7)
    readings.append(f"{tick},{sensor},{state}\r\n")
    stream.extend(struct.pack("<IHB", tick, sensor, state))
save("readings.csv", "".join(readings).encode())
save("readings.bin", stream + b"\x00\xff")

for related in (True, False):
    sales = ["id,date,city,product,qty,price,total,manager"]
    date = datetime(2026, 1, 1)
    for i in range(4800 + seed % 500):
        date += timedelta(minutes=rng.randint(1, 30))
        city, product, qty = rng.randrange(16), rng.randrange(22), rng.randint(1, 12)
        manager = city * 2 + rng.randrange(2) if related else rng.randrange(32)
        spread = 3 if related and product != 0 else 301
        price = 1000 + product * 40 + rng.randrange(spread)
        sales.append(f"{i},{date:%Y-%m-%d %H:%M},C{city},P{product},{qty},{price},{qty*price},M{manager}")
    save("related.csv" if related else "independent.csv", "\n".join(sales).encode())

save("utf.json", json.dumps([{"номер": i, "группа": rng.choice(["А", "Б", "В"]),
                              "код": rng.randrange(1, 101)} for i in range(1100)],
                            ensure_ascii=False).encode())
save("tiny.bin", b"")
save("one.bin", b"\x80")
save("sparse.dat", bytes(45000) + rng.randbytes(100) + bytes(8000))
