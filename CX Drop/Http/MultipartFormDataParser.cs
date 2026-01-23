using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace CX_Drop.Http
{
    public class MultipartFormDataFile
    {
        public string FileName { get; set; }
        public Stream Data { get; set; }
    }
    public static class MultipartFormDataParser
    {
        public static async Task<List<MultipartFormDataFile>> 
            ParseAsync(Stream stream, string boundary)
        {
            // Minimal implementation for demo; for production use a robust parser
            var files = new List<MultipartFormDataFile>();
            // ...parse logic here (omitted for brevity)...
            await Task.Yield(); // 添加此行以避免CS1998警告
            return files;
        }
    }
}