# ilprobe

A .NET 8 command-line tool that finds and repairs one specific and very nasty class of
corruption: **a tiny method header that declares more IL bytes than the method can reach.**

## Why this exists

In ECMA-335 a method body with fewer than 64 IL bytes uses a *tiny header*, a single byte:

```
header = (codeSize << 2) | 0x02
```

`codeSize` is the only record of how long the body is - the IL stream itself has neither a
terminator nor a length field. So if a patch shortens a body but leaves the header declaring
the old size, the extra bytes are still handed to the JIT. Padding them with `0x00` looks
harmless (`0x00` is `nop`) but is not: the CLR refuses a body that keeps executing after a
terminal instruction and raises `InvalidProgramException`.

## Commands

| command | purpose |
|---|---|
| `scan` | walk every method body, report dead-tail defects |
| `inspect` | show header kind, declared size, raw IL and a verdict for one method |
| `probe` | load the assembly and invoke the method for real, to see whether the JIT accepts it |
| `shrink` | repair by shrinking the declared size to the reachable length |
| `retitle` | repair by keeping the size and moving the terminal opcode to the end |

## Detection rule

A body is reported when all three hold:

1. it contains exactly one terminal instruction (`ret` / `throw` / `jmp`)
2. that instruction is not the last one
3. every byte after it is `0x00`

A compiler cannot emit such a body, because the tail would be unreachable. Requiring all
three keeps multi-return methods (which legitimately have code after a `ret`) out of the
report - on a 22,080-method assembly this rule produced exactly one hit.

## exit codes

`scan`   0 clean, 1 findings, 2 error
`probe`  0 ran, 1 InvalidProgramException, 3 other exception, 2 error
`shrink` / `retitle`  0 ok, 2 error

## Build

```bash
dotnet build -c Release
```

The binary lands in `bin/Release/net8.0/ilprobe.exe` (Windows) or `ilprobe` (elsewhere).

## Repair safety

`shrink` and `retitle` are dry runs unless you pass `--write`, and on write they leave the
original next to the patched file as `<name>.bak-ilprobe`. Neither command touches PE headers,
section tables or metadata - only the one header byte (and, for `retitle`, the body bytes inside
the slot it already occupied).
