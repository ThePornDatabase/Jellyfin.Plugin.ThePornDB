namespace ThePornDB.Helpers
{
    internal static class Random
    {
        private static readonly System.Random Instance = new System.Random();
        private static readonly object RandomLock = new object();

        public static double NextDouble()
        {
            lock (RandomLock)
            {
                return Instance.NextDouble();
            }
        }
    }
}
