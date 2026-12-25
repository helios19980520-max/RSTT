# Global shortcuts

| Default | Action |
| --- | --- |
| Ctrl+Alt+R | Start/stop listening |
| MMB | Paste recognized text |
| Ctrl+Alt+C | Show/hide captions |

On the Shortcuts page, click **Change**, physically press the combination, release
it, and click **Save**. Single letters, digits, punctuation, and numpad keys
work with or without modifiers: for example `K`, `9`, `[`, `\`, and `NumPadAdd`
(the numpad `+` key). MMB alone, modifier+MMB, and MMB+key also work. Hold MMB
before pressing the accompanying key. Left/right mouse clicks stay available
for the recorder buttons.

Numpad keys have separate bindings from the main keyboard: `NumPad9` differs
from `9`, and `NumPadAdd` differs from `Plus`. Bindings use Windows virtual-key
codes; punctuation labels use US key names. Saved
codes such as `VK_6B` and `VK_DC` are also accepted and shown as `NumPadAdd` and
`\`. The codes follow [Windows virtual-key definitions](https://learn.microsoft.com/en-us/windows/win32/inputdev/virtual-key-codes).

Escape, Cancel, closing the recorder, or switching away cancels recording.
In the **…** menu, **Reset to default** restores the original shortcut and **Turn off**
unregisters and disables it. Changes
are saved only after registration succeeds. Keyboard conflicts with Windows or
other applications and duplicate RSTT bindings keep the previous working binding.
A saved shortcut that another program holds when RSTT starts stays saved, with the
reason shown below it. Close the other program and restart RSTT, or record another.
Other applications' low-level mouse hooks cannot be enumerated for conflicts.

RSTT only takes a middle click from other programs when it can use it: a paste
shortcut needs recognized text to paste. With MMB+key, a middle click without the
key is repeated when the button is released, so it still reaches the other program.

Recording suppresses RSTT actions. Injected input is ignored by recorder/mouse
hooks, and repeated key-down events do not repeatedly trigger an MMB chord.
See [implementation and validation](PASTE_AND_RECOGNITION_UPDATE.md).
