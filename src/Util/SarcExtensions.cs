namespace terrainBench;

public static class SarcExtensions
{
    extension(CsOead.Sarc sarc)
    {
        public void WriteCompressed(string path, CsOead.Endianness endian, int compressLevel = 7)
        {
            var z = Profiler.BeginZone("Sarc.WriteCompressed");
            
            var toBin = Profiler.BeginZone("Sarc.ToBinary");
            var data = sarc.ToBinary(endian);
            toBin.Dispose();
            
            var compress = Profiler.BeginZone("Yaz0.Compress");
            var compressedData = CsOead.Yaz0.Compress(data, 0, compressLevel);
            compress.Dispose();
            data.Close();
            
            var save = Profiler.BeginZone("File.WriteAllBytes");
            try {
                File.WriteAllBytes(path, compressedData);
            } catch (IOException e) {
                // This can happen when threads race to write to the same file. In that case, just abandon. Another
                // thread is already writing the data.
            }
            save.Dispose();
            
            // Make sure these are cleaned up ASAP to reduce peak usage
            compressedData.Close();
            z.Dispose();
        }
    }
}