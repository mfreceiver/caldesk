"""Edge cases where the checker must stay silent (lenient by design), not raise, and not crash.

Exactly one report is expected from this file: `width` on the line with the ``EXPECTED REPORT`` comment
(a real NameError in CPython: a comprehension inside a class body cannot see the class-level names)."""
from __future__ import annotations

STAR = __import__("math")


def typed_lazy(x: "DoesNotExist") -> "NorThis":
    return x  # with `from __future__ import annotations` the annotations are never evaluated


def except_name_goes_out_of_scope():
    try:
        raise ValueError("x")
    except ValueError as exc:
        pass
    return exc  # lenient: CPython unbinds `exc` after the handler, we do not model that


def deleted_then_read():
    value = 1
    del value
    return value  # lenient: a binding before del is enough for us


def conditional_binding(flag):
    if flag:
        only_in_branch = 1
    return only_in_branch  # lenient: any binding in the function counts


def later_typed(x: "ForwardRef") -> "ForwardRef":
    return x


class ForwardRef:
    pass


def star_import_in_function():
    from os.path import *  # star import: names it brings in are unknown, so this function is not checked
    return join("a", "b") + sep + anything_else


def global_shadow():
    global STAR
    STAR = 2
    return STAR


def walrus_targets():
    if (n := len(STAR.__doc__ or "")) > 0:
        return n
    return [q := 3, q + 1][-1]


def match_bindings(cmd):
    match cmd.split():
        case [action, *rest] as whole if action:
            return action, rest, whole
        case {"op": op, **opts}:
            return op, opts
        case str() as text:
            return text
        case _:
            return None


def star_args(*args, **kwargs):
    return f(*args, **kwargs)  # `f` is the function right below: module-level order is not checked


def f(*args, **kwargs):
    return args, kwargs


def lambda_in_default(items, key=lambda item, *, fallback=STAR.pi: item.get("k", fallback)):
    return [key(i) for i in items]


def comprehension_in_class_body(rows):
    class Inner:
        width = 3
        cells = [r * width for r in rows]  # EXPECTED REPORT: NameError at runtime in CPython (class scope is skipped)

    return Inner


def comprehension_with_enclosing_variable(rows):
    width = 4

    class Inner:
        cells = [r * width for r in rows]  # fine: `width` comes from the enclosing function

    return Inner


def pos_only(a, /, b, *, c=1):
    return a + b + c


def async_helper():
    async def read():
        return 1

    return read


def generator_finally(gen):
    try:
        return next(gen)
    except StopIteration:
        return None
    finally:
        del gen


def nested_comprehension(matrix):
    return [[cell for cell in row if cell] for row in matrix if any(cell for cell in row)]


def private_name_mangling():
    class Inner:
        __secret = 1

        def read(self):
            return self.__secret

    return Inner().read()
