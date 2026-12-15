"""Clean: syntax from Python 3.12 up (PEP 695 type parameters and type alias). py_check must report nothing."""
type Alias = int | None


def generic[T](item: T) -> list[T]:
    return [item]


def bounded[T: str](item: T) -> T:
    return item


class Pair[K, V]:
    def swap(self, pair: tuple[K, V]) -> tuple[V, K]:
        return pair[1], pair[0]


def uses_alias(v: Alias) -> Alias:
    return v


print(generic(1), bounded("x"), Pair().swap((1, 2)), uses_alias(None))
