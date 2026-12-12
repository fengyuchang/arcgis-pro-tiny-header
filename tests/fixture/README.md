# Sample fixtures

Run the generator to produce two real assemblies that differ in exactly one byte:

```bash
cd tests/fixture
dotnet run -c Release -- ../../out
```

```
repaired.dll   header 0x0A (declared 2)  IL = 17 2a 00 00 00 00 00  -> runs
defective.dll  header 0x1E (declared 7)  IL = 17 2a 00 00 00 00 00  -> InvalidProgramException
```

Round trip:

```bash
ilprobe scan  out/defective.dll          # exit 1, one defect
ilprobe probe out/defective.dll --type Fixture.Sample --method get_Flag   # exit 1
ilprobe probe out/repaired.dll  --type Fixture.Sample --method get_Flag   # exit 0, True
```

To exercise the repair path, copy `defective.dll`, then:

```bash
ilprobe shrink <copy>.dll <offset-from-scan> --write
ilprobe scan   <copy>.dll                 # exit 0
```

No proprietary binaries are needed or included; the generator builds everything from this
repository's own source.