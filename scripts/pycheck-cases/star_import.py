"""`from x import *` at module level: the names it brings in are unknown, so undefined-name checking is off
for the whole file. py_check must report nothing here (not even `totally_unknown_name`)."""
from os.path import *

print(join("a", "b"), sep, totally_unknown_name)
