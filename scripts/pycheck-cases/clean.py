"""Clean on purpose: every name below is defined where it is used. py_check must report nothing."""
from __future__ import annotations

import json
import logging
import os as _os
from pathlib import Path


def outer(limit: int, *, base: float = 1.5, hook=lambda rows: [r for r in rows if r.ok]) -> list[int]:
    log = logging.getLogger(__name__)

    def inner(item, transform=lambda v: v * scale, extra=limit + base):
        odd = [v for v in range(item) if v % 2]  # the comprehension target stays local to the comprehension
        return transform(sum(odd)) + extra + len(_os.environ) + len(log.handlers)

    scale = 2  # bound AFTER inner's definition on purpose: closures see it at call time
    rows = [type("R", (), {"ok": True})() for _ in range(3)]
    hits = hook(rows)
    pairs = {k: v for k, v in json.loads('{"a": 1}').items() if v}
    gen = (x + y for x in range(3) for y in range(x))
    while chunk := next(gen, None):
        if chunk > 2:
            break
    try:
        Path("x").read_text()
    except OSError as exc:
        err = exc
    else:
        err = None
    match err:
        case OSError(errno=code) if code:
            described = code
        case _:
            described = -1
    total = inner(2) + sum(pairs.values()) + hits + described
    return [total, *map(int, str(limit))]


def deco(fn):
    return fn


class Shape:
    kind = "shape"
    aliases = [kind] * 2  # a class body sees its own names

    @deco
    def describe(self) -> str:
        return self.kind  # must NOT read the class attribute as a bare name

    @property
    def alias(self):
        return self.aliases[0]


def read_alias(obj: Shape) -> str:
    return obj.alias


COUNT = 0


def bump():
    global COUNT
    COUNT += 1


def module_level_walrus():
    return [y for x in range(3) if (y := x * 2) > 0] + [y]  # the walrus binds in this function scope


class Collected:
    values = [v for v in range(3) if (v := v + 10) > 9]
    first = v  # a walrus inside a comprehension in a class body binds in that class body


def uses_collected():
    return Collected.values, Collected.first


if __name__ == "__main__":
    print(outer(2), read_alias(Shape()), bump, module_level_walrus, uses_collected())
