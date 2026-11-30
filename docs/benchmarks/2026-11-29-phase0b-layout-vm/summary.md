| Configuration | Mode | Runs | Wall ms median (min–max) | CPU ms median | Entries/s median | Peak working set MB median | Allocated MB median | Read ops median |
|---|---|---|---|---|---|---|---|---|
| directory-null-64KiB | cold | 5 | 7,786 (7,711–7,821) | 3,406 | 133,602 | 38.2 | 5.0 | 0 |
| dotnet-baseline | cold | 5 | 7,187 (7,127–7,287) | 3,062 | 144,738 | 31.1 | 5.5 | 0 |
| layout-null-1MiB | cold | 5 | 3,530 (3,497–3,550) | 2,734 | 294,693 | 27.1 | 1.0 | 0 |
| layout-null-4MiB | cold | 5 | 3,506 (3,479–3,593) | 2,812 | 296,690 | 30.1 | 4.0 | 0 |
| directory-null-64KiB | warm | 5 | 1,214 (1,207–1,255) | 1,234 | 856,772 | 33.6 | 5.0 | 0 |
| directory-totals-64KiB | warm | 5 | 1,517 (1,467–1,541) | 1,547 | 685,478 | 165.2 | 148.4 | 0 |
| dotnet-baseline | warm | 5 | 996 (988–1,009) | 1,016 | 1,043,861 | 31.1 | 5.5 | 0 |
| layout-null-1MiB | warm | 5 | 2,742 (2,692–2,773) | 2,781 | 379,304 | 27.1 | 1.0 | 0 |
| layout-null-4MiB | warm | 5 | 2,755 (2,704–2,783) | 2,781 | 377,595 | 30.1 | 4.0 | 0 |
| layout-null-64KiB | warm | 5 | 2,757 (2,749–2,834) | 2,797 | 377,364 | 26.1 | 0.1 | 0 |
| layout-totals-1MiB | warm | 5 | 2,921 (2,889–2,939) | 2,953 | 356,142 | 164.5 | 144.4 | 0 |

Entries per run: 1040204. Every run of a configuration reported the same entry count: True.
