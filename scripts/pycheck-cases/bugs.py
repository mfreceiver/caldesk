"""Broken on purpose: every line with a ``BUG`` comment must be reported by py_check, and no other line."""

import os


def outer():
    def inner():
        return missing_in_nested  # BUG 1: undefined inside a nested function

    def later():
        return helper_defined_later_in_module()  # not a bug for this checker: module-level order is not checked

    return inner, later


def with_default(hint=undefined_default):  # BUG 2: default values are evaluated in the enclosing scope
    return hint


@undefined_decorator  # BUG 3
def decorated():
    return [x for x in range(3) if x > threshold]  # BUG 4: undefined inside a comprehension


class Broken(MissingBase, metaclass=MissingMeta):  # BUG 5: bases and keywords are evaluated where the class is defined
    attribute = 1

    def method(self):
        return attribute  # BUG 6: class-level names are invisible inside methods


lam = lambda: also_undefined  # BUG 7


def uses_global():
    global never_defined_at_module_level
    return never_defined_at_module_level  # BUG 8: declared global but the module never binds it


def outer2():
    def uses_nonlocal():
        nonlocal not_bound_outside
        return not_bound_outside  # BUG 9

    return uses_nonlocal


def after_walrus():
    return [y for x in range(3) if (y := x) >= 0] + [z]  # BUG 10: `z` (the `y` from the walrus IS defined)


def leaks_nowhere(rows):
    squares = [row * row for row in rows]
    return row  # BUG 11: a comprehension target does not exist after the comprehension


def lambda_inside_comprehension(items):
    return [(lambda: tag)() for tag in items if tag] + [label]  # BUG 12: `label` (`tag` IS defined inside)


def annotated(point: MissingType) -> MissingResult:  # BUG 13: annotations are evaluated here (no `from __future__`)
    return point


def helper_defined_later_in_module():  # defined below its use site: module-level order is deliberately not checked
    return 1


def target_only():
    assigned_only = 1  # not reported: an unused assignment is not this checker's business
    return os.sep


print(target_only())
