| Configuration | Mode | Runs | Wall ms median (min–max) | CPU ms median | Entries/s median | Peak working set MB median | Allocated MB median | Read ops median |
|---|---|---|---|---|---|---|---|---|
| directory-null-1MiB | cold | 5 | 8,189 (8,095–8,317) | 3,672 | 127,028 | 38.6 | 5.6 | 0 |
| directory-null-64KiB | cold | 5 | 7,966 (7,908–8,066) | 3,453 | 130,578 | 37.9 | 4.7 | 0 |
| dotnet-baseline | cold | 5 | 7,284 (7,214–7,335) | 3,047 | 142,815 | 31.1 | 5.5 | 0 |
| directory-count-64KiB | warm | 5 | 1,216 (1,206–1,268) | 1,234 | 855,395 | 33.3 | 4.7 | 0 |
| directory-null-1MiB | warm | 5 | 1,514 (1,507–1,533) | 1,531 | 686,968 | 34.1 | 5.6 | 0 |
| directory-null-256KiB | warm | 5 | 1,311 (1,301–1,321) | 1,312 | 793,326 | 33.6 | 4.9 | 0 |
| directory-null-4KiB | warm | 5 | 1,231 (1,213–1,263) | 1,250 | 845,068 | 33.2 | 4.6 | 0 |
| directory-null-4MiB | warm | 5 | 2,325 (2,309–2,370) | 2,344 | 447,477 | 37.8 | 8.6 | 0 |
| directory-null-64KiB | warm | 5 | 1,249 (1,236–1,280) | 1,266 | 832,858 | 33.3 | 4.7 | 0 |
| directory-totals-64KiB | warm | 5 | 1,462 (1,451–1,647) | 1,516 | 711,340 | 165.0 | 148.1 | 0 |
| dotnet-baseline | warm | 5 | 1,031 (1,014–1,088) | 1,031 | 1,009,263 | 31.2 | 5.5 | 0 |

Entries per run: 1040200. Every run of a configuration reported the same entry count: True.
