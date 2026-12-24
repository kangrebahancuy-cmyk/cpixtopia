using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PixelWorldsServer2.Tests
{
    /// <summary>
    /// Minimal, dependency free test framework so the tests can run without any NuGet
    /// download (only the server project and its own packages are needed).
    /// </summary>
    internal static class Check
    {
        public static void True(bool condition, string message)
        {
            if (!condition)
                throw new AssertionException(message);
        }

        public static void False(bool condition, string message)
        {
            if (condition)
                throw new AssertionException(message);
        }

        public static void Equal<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new AssertionException($"{message} (expected: {Format(expected)}, actual: {Format(actual)})");
        }

        public static void NotEqual<T>(T unexpected, T actual, string message)
        {
            if (EqualityComparer<T>.Default.Equals(unexpected, actual))
                throw new AssertionException($"{message} (value: {Format(actual)})");
        }

        public static void Contains(string haystack, string needle, string message)
        {
            if (haystack == null || !haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
                throw new AssertionException($"{message} (expected to contain '{needle}', actual: '{haystack}')");
        }

        public static void DoesNotContain(string haystack, string needle, string message)
        {
            if (haystack != null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
                throw new AssertionException($"{message} (must not contain '{needle}', actual: '{haystack}')");
        }

        public static void InRange(int value, int minimum, int maximum, string message)
        {
            if (value < minimum || value > maximum)
                throw new AssertionException($"{message} (value {value} is not in {minimum}..{maximum})");
        }

        public static void NotNull(object value, string message)
        {
            if (value == null)
                throw new AssertionException(message + " (value was null)");
        }

        public static TException Throws<TException>(Action action, string message) where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException ex)
            {
                return ex;
            }
            catch (Exception ex)
            {
                throw new AssertionException($"{message} (threw {ex.GetType().Name} instead of {typeof(TException).Name})");
            }

            throw new AssertionException($"{message} (no exception was thrown)");
        }

        private static string Format<T>(T value)
        {
            if (value == null)
                return "null";

            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }
    }

    internal sealed class AssertionException : Exception
    {
        public AssertionException(string message) : base(message)
        {
        }
    }

    internal sealed class TestCase
    {
        public string Name;
        public Action Body;

        public TestCase(string name, Action body)
        {
            Name = name;
            Body = body;
        }
    }

    internal static class TestProgram
    {
        private static readonly List<TestCase> tests = new List<TestCase>();

        private static int Main(string[] args)
        {
            string filter = args != null && args.Length > 0 ? args[0] : null;

            ParserAndInventoryTests.Register(tests);
            ProtocolIntegrationTests.Register(tests);
            AdminConsoleTests.Register(tests);

            Console.WriteLine("PixelWorldsServer2 test suite");
            Console.WriteLine($"Running {tests.Count} test(s){(filter == null ? string.Empty : " filtered by '" + filter + "'")}...");
            Console.WriteLine();

            int passed = 0;
            int failed = 0;
            List<string> failures = new List<string>();

            foreach (TestCase test in tests)
            {
                if (filter != null && !test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    test.Body();
                    passed++;
                    Console.WriteLine($"  PASS  {test.Name}");
                }
                catch (Exception ex)
                {
                    failed++;
                    failures.Add($"{test.Name}: {ex.GetType().Name}: {ex.Message}");
                    Console.WriteLine($"  FAIL  {test.Name}");
                    Console.WriteLine($"        {ex.GetType().Name}: {ex.Message}");
                }
            }

            Console.WriteLine();
            Console.WriteLine($"Result: {passed} passed, {failed} failed.");

            if (failed > 0)
            {
                Console.WriteLine();
                Console.WriteLine("Failures:");

                foreach (string failure in failures)
                    Console.WriteLine("  - " + failure);

                return 1;
            }

            return 0;
        }
    }
}
