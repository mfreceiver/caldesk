"""The one error the VM tools share: ``WvmError``, what ``winvm.need`` raises for an agent reply that says ``ok: false``.

Its own module because ``tools/winvm.py`` is loaded two ways: imported as the module ``winvm`` (by
``winvm_scenarios``, by ``winvm_batch3``) and run as the script (``python3 tools/winvm.py scenario batch3``:
``__main__``). Loaded as a script it is a second copy of every class it defines, and the ``need`` it hands to
``run_batch3`` raised a ``WvmError`` of its own - one that the ``except WvmError`` of the imported
``winvm_scenarios`` never saw (2026-12-15, review P1-1): a script that ran and failed (``COMMAND_FAILED``) passed
for a lost reply, and after a lost Stop-Process the shell's state afterwards was read as the proof of the stop.
With the class defined here, both copies raise and catch the same object.

No imports: this module is at the bottom, so that everyone can import it without a cycle.
"""

from __future__ import annotations


class WvmError(Exception):
    """虚拟机代理返回的错误，code 是代理给的错误码。"""

    def __init__(self, code: str, detail: str):
        super().__init__(detail)
        self.code = code
        self.detail = detail
