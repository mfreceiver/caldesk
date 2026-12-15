#!/usr/bin/env python3
"""scripts/py_check.py — Python 工具的最小静态检查（只用标准库，不需要安装任何东西）。

对每个 .py 文件检查两件事：
  1. 语法能解析（等价于 py_compile，但不写 __pycache__）；
  2. 未定义名：某个作用域里读取了一个既不是内置名、也不是模块级名字、也不是本作用域或外层函数作用域绑定的名字。
     这类错误只会在运行到那一行时才抛 NameError —— 对要跑半小时的实机脚本来说就是半小时后才知道。

只报告确定的问题，不做风格检查（风格、未使用变量等交给 ruff / pyflakes，装了的话再跑）。
有意不报的情况（宁可漏报，不误报）：模块级名字的先后顺序、globals()[...] 这类动态绑定、
`from x import *` 带进来的名字、同一函数里先 del / 先走出 except 分支再读、只在分支里赋值的名字。
用法：
  python3 scripts/py_check.py [文件或目录 ...]   检查（默认 tools/），有问题时退出码 1
  python3 scripts/py_check.py --self-test        用 scripts/pycheck-cases/ 里的样例验证检查器本身
"""
from __future__ import annotations

import ast
import builtins
import glob
import os
import sys

FUNC_NODES = (ast.FunctionDef, ast.AsyncFunctionDef, ast.Lambda)
NAMED_NODES = (ast.FunctionDef, ast.AsyncFunctionDef, ast.ClassDef)  # these bind their own name in the enclosing scope
COMP_NODES = (ast.ListComp, ast.SetComp, ast.DictComp, ast.GeneratorExp)
SCOPE_NODES = NAMED_NODES + (ast.Lambda,) + COMP_NODES
BUILTINS = frozenset(dir(builtins)) | {
    "__class__", "__file__", "__name__", "__doc__", "__package__", "__spec__", "__loader__", "__builtins__", "__path__",
}
CASES_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "pycheck-cases")
MARKERS = ("# BUG", "# EXPECTED REPORT")
_lazy_annotations = False  # set per file in check_source(): annotations are not evaluated


class Scope:
    """One lexical scope: the module, a function/lambda body, a class body or a comprehension."""

    def __init__(self, name: str, bound=(), is_class: bool = False):
        self.name = name
        self.is_class = is_class
        self.env: tuple[set[str], ...] = ()  # bound names of the enclosing FUNCTION scopes, innermost last
        self.bound: set[str] = set(bound)
        self.loads: list[tuple[str, ast.Name]] = []
        self.nested: list[tuple[ast.AST, str, set[str]]] = []  # (scope node, label, names it binds here by walrus)
        self.globals: set[str] = set()
        self.nonlocals: set[str] = set()
        self.star_import = False


def _all_args(args: ast.arguments) -> list[ast.arg]:
    return [*args.posonlyargs, *args.args, *args.kwonlyargs] + [a for a in (args.vararg, args.kwarg) if a is not None]


def _type_param_names(node: ast.AST) -> set[str]:
    return {tp.name for tp in getattr(node, "type_params", ())}


def _label(node: ast.AST) -> str:
    return getattr(node, "name", None) or ("<lambda>" if isinstance(node, ast.Lambda) else "<comp>")


def _signature_parts(node: ast.AST) -> list[ast.AST]:
    """Parts of a nested def/class that are evaluated in the ENCLOSING scope: decorators, default values,
    base classes, type-parameter bounds, and annotations when they are evaluated. Parameter NAMES do not bind here."""
    if isinstance(node, ast.ClassDef):
        parts: list = [*node.decorator_list, *node.bases, *(kw.value for kw in node.keywords)]
    else:
        a = node.args
        parts = [*getattr(node, "decorator_list", ()), *a.defaults, *(d for d in a.kw_defaults if d is not None)]
        if not _lazy_annotations and not getattr(node, "type_params", ()):  # PEP 695: parameterized defs are lazy too
            parts += [x.annotation for x in _all_args(a) if x.annotation is not None]
            if getattr(node, "returns", None) is not None:
                parts.append(node.returns)
    parts += [getattr(tp, attr, None) for tp in getattr(node, "type_params", ()) for attr in ("bound", "default")]
    return [p for p in parts if p is not None]


def _scan(nodes: list[ast.AST], scope: Scope, walrus: set[str]) -> None:
    """Visit ``nodes`` and everything below them that is evaluated in ``scope``. Nested scopes are recorded in
    ``scope.nested`` and not entered here. Names bound by a walrus expression also go to ``walrus`` (inside a
    comprehension that is the enclosing scope, PEP 572)."""
    for node in nodes:
        if isinstance(node, SCOPE_NODES):
            scope.nested.append((node, _label(node), set()))
            if isinstance(node, ast.Lambda):
                _scan(_signature_parts(node), scope, walrus)
            elif isinstance(node, NAMED_NODES):
                scope.bound.add(node.name)
                _scan(_signature_parts(node), scope, walrus)
            else:
                _scan([node.generators[0].iter], scope, walrus)  # only the first iterable runs in the enclosing scope
            continue
        if isinstance(node, ast.NamedExpr):
            if isinstance(node.target, ast.Name):
                scope.bound.add(node.target.id)
                walrus.add(node.target.id)
            _scan([node.value], scope, walrus)
            continue
        if isinstance(node, ast.AnnAssign):
            parts = [node.target] + ([node.value] if node.value is not None else [])
            _scan([*parts, *([] if _lazy_annotations else [node.annotation])], scope, walrus)
            continue
        if isinstance(node, ast.Name):
            if isinstance(node.ctx, ast.Load):
                scope.loads.append((node.id, node))
            else:
                scope.bound.add(node.id)  # Store or Del
        elif isinstance(node, (ast.Import, ast.ImportFrom)):
            for alias in node.names:
                if alias.name == "*":
                    scope.star_import = True
                else:
                    scope.bound.add((alias.asname or alias.name).split(".")[0])
        elif isinstance(node, ast.ExceptHandler):
            if node.name:
                scope.bound.add(node.name)
        elif isinstance(node, (ast.MatchAs, ast.MatchStar)):
            if node.name:
                scope.bound.add(node.name)
        elif isinstance(node, ast.MatchMapping):
            if node.rest:
                scope.bound.add(node.rest)
        elif isinstance(node, ast.Global):
            scope.globals.update(node.names)
        elif isinstance(node, ast.Nonlocal):
            scope.nonlocals.update(node.names)
        elif isinstance(node, ast.TypeAlias):
            scope.bound |= _type_param_names(node)
        _scan(list(ast.iter_child_nodes(node)), scope, walrus)


def _scope_of(node: ast.AST, label: str, walrus: set[str]) -> Scope:
    """Build the Scope of one scope node; names it binds by walrus go to ``walrus`` (its enclosing scope).
    ``Scope.env`` is filled in by the caller once the enclosing scope is fully known."""
    if isinstance(node, COMP_NODES):
        scope = Scope(label)
        for g in node.generators:
            scope.bound.update(n.id for n in ast.walk(g.target) if isinstance(n, ast.Name))
        inner: list[ast.AST] = [g.iter for g in node.generators[1:]]
        for g in node.generators:
            inner += list(g.ifs)
        inner += [node.key, node.value] if isinstance(node, ast.DictComp) else [node.elt]
        _scan(inner, scope, walrus)
        return scope
    bound: set[str] = set()
    if isinstance(node, FUNC_NODES):
        bound.update(x.arg for x in _all_args(node.args))
    bound |= _type_param_names(node)
    body: list[ast.AST] = [node.body] if isinstance(node, ast.Lambda) else list(node.body)  # else: class or module body
    scope = Scope(label, bound, is_class=isinstance(node, ast.ClassDef))
    _scan(body, scope, scope.bound)
    return scope


def check_source(source: str, path: str = "<string>") -> list[str]:
    """Return a sorted list of ``file:line:col: problem`` strings; empty when nothing certain is wrong."""
    global _lazy_annotations
    try:
        tree = ast.parse(source, filename=path)
    except SyntaxError as ex:
        return [f"{path}:{ex.lineno}:{ex.offset}: syntax error: {ex.msg}"]
    _lazy_annotations = sys.version_info >= (3, 14) or any(
        isinstance(s, ast.ImportFrom) and s.module == "__future__" and any(a.name == "annotations" for a in s.names)
        for s in tree.body)

    scopes = [_scope_of(tree, "<module>", set())]
    index = 0
    while index < len(scopes):
        scope = scopes[index]
        index += 1
        children = [_scope_of(nested, label, walrus) for nested, label, walrus in scope.nested]
        for (_, _, walrus), child in zip(scope.nested, children):  # walrus names are bound in THIS scope
            scope.bound |= walrus
        for (nested, _, _), child in zip(scope.nested, children):
            # class-level names are invisible to the code nested inside a class body; everything else closes over it
            child.env = scope.env if scope.is_class else scope.env + (scope.bound,)
            scopes.append(child)

    module_names = scopes[0].bound
    errors: dict[tuple[int, int, str], str] = {}
    for scope in scopes:
        if scope.star_import:
            continue
        for name, node in scope.loads:
            if name in scope.bound or name in BUILTINS:
                continue
            in_env = any(name in s for s in scope.env)
            if name in scope.nonlocals:
                problem = None if in_env else "nonlocal name is not bound in any enclosing function"
            elif name in scope.globals:
                problem = None if name in module_names else "global name is never defined at module level"
            elif in_env or name in module_names:
                continue
            else:
                problem = "undefined name"
            if problem:
                errors.setdefault((node.lineno, node.col_offset, name),
                                  f"{path}:{node.lineno}:{node.col_offset}: {problem} '{name}' (in {scope.name})")
    return [errors[k] for k in sorted(errors)]


def self_test() -> int:
    """Every case file lists what must be reported: lines marked ``# BUG`` / ``# EXPECTED REPORT`` and no others."""
    ok = True
    for path in sorted(glob.glob(os.path.join(CASES_DIR, "*.py"))):
        name = os.path.basename(path)
        with open(path, encoding="utf-8") as fh:
            lines = fh.read().splitlines()
        if name.endswith("_py312.py") and sys.version_info < (3, 12):
            print(f"SKIP {name} (needs Python 3.12 syntax)")
            continue
        reports = check_source("\n".join(lines), name)
        reported = {int(r.split(":", 3)[1]) for r in reports if ": syntax error: " not in r}
        expected = {n for n, line in enumerate(lines, 1) if any(m in line for m in MARKERS)}
        for r in reports:
            if ": syntax error: " in r:
                print(f"FAIL {name}: {r}")
        for n in sorted(expected - reported):
            print(f"FAIL {name}:{n}: should be reported, was not: {lines[n - 1].strip()}")
        for n in sorted(reported - expected):
            print(f"FAIL {name}:{n}: reported but the line is marked as correct: {lines[n - 1].strip()}")
        ok &= expected == reported and not any(": syntax error: " in r for r in reports)
    print("py_check self-test: PASS" if ok else "py_check self-test: FAIL")
    return 0 if ok else 1


def _python_files(target: str) -> list[str]:
    if os.path.isdir(target):
        return sorted(glob.glob(os.path.join(target, "**", "*.py"), recursive=True))
    return [target]


def main(argv: list[str]) -> int:
    sys.setrecursionlimit(10000)
    if argv == ["--self-test"]:
        return self_test()
    files = [f for target in (argv or ["tools"]) for f in _python_files(target) if "__pycache__" not in f.split(os.sep)]
    problems: list[str] = []
    for path in files:
        try:
            with open(path, encoding="utf-8") as fh:
                problems += check_source(fh.read(), path)
        except Exception as ex:  # a crash must fail the check loudly instead of letting the file through
            problems.append(f"{path}: py_check could not check this file ({ex!r})")
    for problem in sorted(set(problems)):
        print("ERROR:", problem, file=sys.stderr)
    if problems:
        print(f"FAILED: {len(set(problems))} problem(s) in {len(files)} Python file(s)", file=sys.stderr)
        return 1
    print(f"OK: {len(files)} 个 Python 文件语法正确、无未定义名")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
