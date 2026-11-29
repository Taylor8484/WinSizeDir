// SPDX-License-Identifier: GPL-3.0-or-later
//
// Minimal test registry and assertion macros, to avoid a third-party dependency.
#pragma once

#include <cstdio>
#include <functional>
#include <string>
#include <utility>
#include <vector>

namespace foldersize::spike::test
{

struct TestCase
{
    const char* name;
    void (*body)();
};

std::vector<TestCase>& Registry();

struct Registrar
{
    Registrar(const char* name, void (*body)()) { Registry().push_back({name, body}); }
};

// Records a failure in the running test. Tests continue after a failed CHECK so that
// one run reports every problem.
void RecordFailure(const char* file, int line, const char* expression, const std::string& detail);

// Records an informational measurement printed in the run log (for the session report).
void RecordNote(const std::string& note);

} // namespace foldersize::spike::test

#define FS_TEST_CONCAT_INNER(a, b) a##b
#define FS_TEST_CONCAT(a, b) FS_TEST_CONCAT_INNER(a, b)

// NOLINTBEGIN(cppcoreguidelines-macro-usage)
#define TEST_CASE(name)                                                                                      \
    static void FS_TEST_CONCAT(TestBody_, name)();                                                           \
    static const ::foldersize::spike::test::Registrar FS_TEST_CONCAT(registrar_, name)(                      \
        #name, &FS_TEST_CONCAT(TestBody_, name));                                                            \
    static void FS_TEST_CONCAT(TestBody_, name)()

#define CHECK(expression)                                                                                    \
    do                                                                                                       \
    {                                                                                                        \
        if (!(expression))                                                                                   \
        {                                                                                                    \
            ::foldersize::spike::test::RecordFailure(__FILE__, __LINE__, #expression, std::string());        \
        }                                                                                                    \
    } while (false)

#define CHECK_EQ(actual, expected)                                                                           \
    do                                                                                                       \
    {                                                                                                        \
        const auto& fsActual = (actual);                                                                     \
        const auto& fsExpected = (expected);                                                                 \
        if (!(fsActual == fsExpected))                                                                       \
        {                                                                                                    \
            ::foldersize::spike::test::RecordFailure(__FILE__, __LINE__, #actual " == " #expected,           \
                                                     "actual=" + std::to_string(fsActual) +                  \
                                                         " expected=" + std::to_string(fsExpected));         \
        }                                                                                                    \
    } while (false)
// NOLINTEND(cppcoreguidelines-macro-usage)
