// SPDX-License-Identifier: GPL-3.0-or-later
//
// Runs every registered test and prints one line per test. Exit code 0 only if all
// tests pass. Needs no elevation and loads nothing into any other process.
#include "test_framework.h"

#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

namespace foldersize::spike::test
{
namespace
{

int g_failures = 0;
std::vector<std::string> g_notes;

} // namespace

std::vector<TestCase>& Registry()
{
    static std::vector<TestCase> registry;
    return registry;
}

void RecordFailure(const char* file, int line, const char* expression, const std::string& detail)
{
    ++g_failures;
    std::printf("    FAILED %s(%d): %s %s\n", file, line, expression, detail.c_str());
}

void RecordNote(const std::string& note)
{
    g_notes.push_back(note);
}

} // namespace foldersize::spike::test

int main(int argc, char** argv)
{
    using foldersize::spike::test::Registry;
    const char* filter =
        (argc > 1) ? argv[1] : nullptr; // NOLINT(cppcoreguidelines-pro-bounds-pointer-arithmetic)
    int passed = 0;
    int failed = 0;
    for (const auto& test : Registry())
    {
        if (filter != nullptr && std::strstr(test.name, filter) == nullptr)
        {
            continue;
        }
        const int before = foldersize::spike::test::g_failures;
        std::printf("[ RUN  ] %s\n", test.name);
        test.body();
        if (foldersize::spike::test::g_failures == before)
        {
            ++passed;
            std::printf("[ PASS ] %s\n", test.name);
        }
        else
        {
            ++failed;
            std::printf("[ FAIL ] %s\n", test.name);
        }
        for (const auto& note : foldersize::spike::test::g_notes)
        {
            std::printf("    note: %s\n", note.c_str());
        }
        foldersize::spike::test::g_notes.clear();
    }
    std::printf("%d passed, %d failed\n", passed, failed);
    return failed == 0 ? 0 : 1;
}
