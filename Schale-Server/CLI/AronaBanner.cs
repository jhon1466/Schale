using System.Text;

namespace Schale.CLI
{
    /// <summary>Arona's face, printed at the top of the server log. Braille cells (2x4 dots), so the output has to be UTF-8.</summary>
    internal static class AronaBanner
    {
        // Blank cells are U+2800, not spaces: GM Tools draws them at the same width as the dotted ones.
        private const string Art = """
            ⠀⠀⠀⠀⠀⠀⠀⠀⠀⠀⠀⠀⠀⠀⢀⢠⢄⠽⣿⣿⣿⣿⣿⢤⢄⢀⠀⠀⠀⠀⢀⣤⣤⣤⣤⣤⣄⣀⣀⢀⢀
            ⠀⠀⠀⠀⠀⠀⠀⠀⠀⠀⠀⢀⢔⢽⢿⢽⢿⢵⢜⢽⢿⣿⣿⡾⢽⢽⠗⢄⣴⣿⣿⣿⣿⣿⣿⣿⣿⣿⢹⣽⢿⣿⣿⣿⠗⠁
            ⠀⠀⠀⠀⠀⠀⠀⠀⠀⢠⢞⢽⢿⢽⣿⢝⣱⣥⣶⣷⣍⠲⢭⣍⣿⣶⢸⣿⣿⣿⣿⣿⣿⣿⣿⣿⣿⣿⣯⣭⡿⠟⠉
            ⠀⠀⠀⠀⠀⠀⠀⢀⢼⢽⢽⢽⢟⣼⢷⠿⢛⣫⢭⣭⢭⣭⢴⣘⠛⠛⢴⣝⢿⢿⢿⣿⣿⣿⣿⣿⣿⠿⠛⠁
            ⠀⠀⠀⠀⠀⠀⢀⢽⢝⢽⢽⢭⢿⢍⢵⣾⢿⣽⢿⢹⢿⣿⢿⣿⢿⣿⢆⢉⢙⣻⢿⢿⠟⠛⠉⠁
            ⠀⠀⠀⠀⠀⢀⢝⢽⢽⢽⠟⢼⢇⣽⢿⣽⣿⣿⢏⣿⢿⣿⢿⣿⢿⣿⢿⢽⢷⡝⣿⣽⢝⠄
            ⠀⠀⠀⠀⠀⢼⢝⢽⢽⢽⢼⢝⢼⣽⢿⣿⣿⣿⢸⣿⣿⣿⣿⣿⣿⣿⣿⣼⣿⣿⢌⢹⢿⢝
            ⠀⠀⠀⠀⢀⢽⢽⢽⢽⢵⢿⢱⢽⣽⢿⣿⣿⣍⣿⣿⢿⣿⣿⣿⣿⣿⣿⣿⢿⣿⢿⡜⢿⢽⢕
            ⠀⠀⠀⠀⢘⢽⢽⢽⢝⢸⠍⢼⢿⣽⢿⢿⣿⣏⣿⣿⢸⣿⣿⣿⣿⣿⢿⢽⢼⣽⢿⢵⢿⢽⠕⠄
            ⠀⠀⠀⠀⢘⢽⢝⢽⠅⢽⢕⢽⢯⢵⢶⣶⣶⣽⣿⡟⢸⣿⢿⣿⢿⣿⢿⡽⢼⣽⢿⢽⢽⢽⢕⢅
            ⠀⠀⠀⢐⢝⢽⢝⢽⠅⢽⢸⢽⢟⣽⣿⣿⣿⣿⢿⣧⢿⣿⢿⣽⢿⣽⢟⢵⢿⢽⢿⢽⢽⠕⢕⠈
            ⠀⠀⢐⢕⢝⢽⢝⢝⠕⢕⣔⠙⠁⠄⠀⡙⢿⣿⢿⣽⢿⣽⢿⣽⢿⢽⢝⢵⢾⢽⢿⢽⢽⢅⠕⠅⠅
            ⠀⢠⢝⢵⢝⢽⢩⣥⡁⢽⠃⣼⠁⠀⠙⢿⣾⣿⢿⢽⣿⢽⢿⢽⢽⢽⢽⢽⢿⢽⢽⠝⢽⢔⠕⠀⠅
            ⠀⢵⢽⢽⢝⢕⢿⣼⣛⢽⣷⣇⠀⠀⠁⢸⣿⣿⢽⢽⣿⢽⢿⢽⢝⢼⢽⡄⢹⢽⢝⢕⠅⢕⠕⠀⠁
            ⢘⢽⢟⢽⢝⢵⠜⢿⣿⣽⢽⣟⣅⢀⢠⣿⣿⣿⣿⢽⢿⣽⢽⢽⢽⢽⢝⡇⢼⢽⢽⠜⠔⢕⢕⠅
            ⠘⢽⢘⢽⢽⢽⠕⢍⢻⣿⢽⣿⣿⣿⣿⣿⣿⣿⣿⣿⣽⣷⢽⢽⢽⢝⣿⢿⢽⠝⢕⠅⢕⢕⢜⢅
            ⠀⢝⠘⢽⢿⢽⠅⠕⠝⣿⡎⢿⣿⣿⣿⣿⣿⣿⣿⣿⣿⣿⣿⣿⣷⣾⣿⢝⠕⢄⠝⢕⢝⢴⢽⢵
            ⠀⠀⠁⠀⢽⢽⢷⠁⢿⣜⢿⣾⢿⣿⣿⣿⣿⣾⣿⣿⣿⣿⣿⣿⣿⣿⠏⠄⠇⢽⢗⢽⢙⢽⢽⠅⠅
            ⠀⠀⠀⠀⠀⠉⠙⠑⠌⠿⣿⠁⢷⣽⠻⣿⣿⣿⣿⣿⣿⣿⣿⣿⢟⡽⣅⢥⢅⢝⢽⢅⠜⢽⢿⠁⠁
            ⠀⠀⠀⠀⠀⠀⠀⠀⠀⠀⠈⠁⠈⠛⠀⢿⣝⡻⢟⣛⠟⢭⠝⢸⠿⠁⢻⢵⢴⢁⠝⠀⢵⠼⠁
            ⠀⠀⠀⠀⠀⠀⠀⠀⠀⠀⠀⢀⢀⣴⢅⢵⢿⣽⢽⣵⢅⢱⢔⢄⢀⠀⠀⠁⠝⢍
            ⠀⠀⠀⠀⠀⠀⠀⢀⣤⣴⣾⣿⣿⣿⡏⣿⣶⣿⣿⣾⣿⣕⢝⣽⣿⣿⣿⣴⢅⠸⠆
            """;

        /// <summary>Call before anything replaces Console.Out: changing the encoding recreates it.</summary>
        public static void UseUtf8()
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); }
            catch (IOException) { /* no console attached */ }
        }

        public static void Print()
        {
            Console.WriteLine(Art);
            Console.WriteLine();
            Console.WriteLine("Schale Server - Blue Archive");
            Console.WriteLine();
        }
    }
}
