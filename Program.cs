using System.IO;
using System.Net.Http;
using System.Numerics;
using System.Text.Json;
using System.Threading.Tasks;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using OpenCvSharp;

namespace Israel_Bad_Apple
{
    internal class Program
    {
        static List<Item> Points;

        static async Task Main(string[] args)
        {
            GetPoints();

            // Calculate min/max properly
            //32.053288, 34.738010
            float maxLongitude = (float)Points.Max(x => x.lng) + 0.25f;
            float minLongitude = (float)Points.Min(x => x.lng) - 0.25f;
            float maxLatitude = (float)Points.Max(x => x.lat) + 0.25f;
            float minLatitude = (float)Points.Min(x => x.lat) - 0.25f;

            Console.WriteLine($"Lon: {minLongitude} to {maxLongitude}");
            Console.WriteLine($"Lat: {minLatitude} to {maxLatitude}");

            // Calculate ratio based on longitude and latitude differences and adjust image dimensions
            float lonDiff = maxLongitude - minLongitude;
            float latDiff = maxLatitude - minLatitude;
            
            // Adjust ratio to prevent squishing (latitude degrees are longer than longitude degrees, 
            // but for a simple aspect ratio based on degrees this will roughly give an un-squished map)
            // A more accurate formula would multiply lonDiff by Math.Cos(midLat)
            int targetWidth = 1600;
            int targetHeight = (int)(targetWidth * (latDiff / lonDiff));
            
            // Limit height to reasonable bounds (e.g., if ratio is extreme)
            

            // Request an image via a WMS service (Terrestris OSM WMS)
            // EPSG:4326 uses the format BBOX=min_lon,min_lat,max_lon,max_lat
            int imgWidth = targetWidth;
            int imgHeight = targetHeight;
            string wmsUrl = $"https://ows.terrestris.de/osm/service?SERVICE=WMS&VERSION=1.1.1&REQUEST=GetMap&FORMAT=image/png&TRANSPARENT=true&LAYERS=OSM-WMS-no-labels&STYLES=&WIDTH={imgWidth}&HEIGHT={imgHeight}&SRS=EPSG:4326&BBOX={minLongitude},{minLatitude},{maxLongitude},{maxLatitude}";

            Console.WriteLine("Downloading map image...");

            using var httpClient = new HttpClient();
            try
            {
                var response = await httpClient.GetAsync(wmsUrl);

                if (!response.IsSuccessStatusCode)
                {
                    string errorContent = await response.Content.ReadAsStringAsync();
                    Console.WriteLine($"Error: {response.StatusCode}");
                    Console.WriteLine($"Response Content: {errorContent}");
                    return;
                }

                var imageBytes = await response.Content.ReadAsByteArrayAsync();
                
                // Load points image and scale it down
                using var pointImage = SixLabors.ImageSharp.Image.Load<Rgba32>("D:\\GitHub\\Israel_Bad_Apple\\point.png");
                pointImage.Mutate(x => x.Resize(pointImage.Width / 6, pointImage.Height / 6));

                // Process first 10 frames of the video
                string videoPath = "D:\\GitHub\\Israel_Bad_Apple\\[Alstroemeria Records]Bad Apple!! feat.nomico(Shadow Animation Version)[ACVS.008_Tr.00].mp4";
                using var videoCapture = new VideoCapture(videoPath);
                
                if (!videoCapture.IsOpened())
                {
                    Console.WriteLine("Failed to open video file.");
                    return;
                }

                int frameCount = videoCapture.FrameCount;
                string outputDir = "FramesOutput";
                Directory.CreateDirectory(outputDir);

                // Load base map image
                using var baseMapImage = SixLabors.ImageSharp.Image.Load<Rgba32>(imageBytes);

                Console.WriteLine("Processing video frames...");
                
                // Precalculate point positions on the map to save heavily on CPU during loops
                var precalcPoints = new List<(int px, int py, int drawX, int drawY)>();
                foreach (var point in Points)
                {
                    float px = imgWidth * (float)(point.lng - minLongitude) / lonDiff;
                    float py = imgHeight * (float)(maxLatitude - point.lat) / latDiff;
                    if (px >= 0 && py >= 0 && px < imgWidth && py < imgHeight)
                    {
                        precalcPoints.Add(((int)px, (int)py, (int)px - (pointImage.Width / 2), (int)py - (pointImage.Height / 2)));
                    }
                }

                var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount };
                var framesData = new List<(int Index, byte[] PixelData, int Width, int Height)>();

                // First read all frames sequentially (OpenCV requires sequential reading)
                for (int i = 0; i < frameCount; i++)
                {
                    string expectedPath = Path.Combine(outputDir, $"frame_{i:D4}.png");
                    if (File.Exists(expectedPath))
                    {
                        if (!videoCapture.Grab()) break; // Advance the video without decoding
                        Console.WriteLine($"Skipped existing frame {i}");
                        continue;
                    }

                    using var frame = new Mat();
                    if (!videoCapture.Read(frame) || frame.Empty()) break;

                    using var grayFrame = new Mat();
                    Cv2.CvtColor(frame, grayFrame, ColorConversionCodes.BGR2GRAY);
                    
                    int videoWidth = frame.Width;
                    int videoHeight = frame.Height;
                    
                    // Copy into managed array so we can process safely in background threads
                    byte[] pixels = new byte[videoWidth * videoHeight];
                    System.Runtime.InteropServices.Marshal.Copy(grayFrame.Data, pixels, 0, pixels.Length);
                    
                    framesData.Add((i, pixels, videoWidth, videoHeight));
                }

                Console.WriteLine($"Extracted {framesData.Count} frames. Rendering in parallel...");

                // Execute image rendering in true CPU parallel
                if (framesData.Count > 0)
                {
                    Parallel.ForEach(framesData, parallelOptions, fd =>
                    {
                        var (frameIndex, pixels, videoWidth, videoHeight) = fd;
                        float scaleX = (float)videoWidth / imgWidth;
                        float scaleY = (float)videoHeight / imgHeight;

                        using var frameMapImage = baseMapImage.Clone();
                        
                        frameMapImage.Mutate(ctx =>
                        {
                            foreach (var p in precalcPoints)
                            {
                                int vidX = (int)(p.px * scaleX);
                                int vidY = (int)(p.py * scaleY);
                                
                                if (vidX >= 0 && vidX < videoWidth && vidY >= 0 && vidY < videoHeight)
                                {
                                    byte pixelValue = pixels[vidY * videoWidth + vidX];
                                    if (pixelValue > 128) // White pixel threshold
                                    {
                                        var drawPosition = new SixLabors.ImageSharp.Point(p.drawX, p.drawY);
                                        ctx.DrawImage(pointImage, drawPosition, 1f);
                                    }
                                }
                            }
                        });

                        string tempOutputPath = Path.Combine(outputDir, $"frame_{frameIndex:D4}.png");
                        frameMapImage.Save(tempOutputPath);
                        Console.WriteLine($"Saved {tempOutputPath}");
                    });
                }
                
                Console.WriteLine("Finished processing frames.");

                // Compile frames into an MP4 and add the original soundtrack using FFmpeg
                Console.WriteLine("Compiling frames into video using FFmpeg...");
                double fps = videoCapture.Fps;
                if (fps <= 0) fps = 30; // fallback

                string outputVideoPath = "Final_Bad_Apple_Israel.mp4";
                string ffmpegArgs = $"-y -framerate {fps.ToString(System.Globalization.CultureInfo.InvariantCulture)} -i \"{Path.Combine(outputDir, "frame_%04d.png")}\" -i \"{videoPath}\" -c:v libx264 -pix_fmt yuv420p -c:a aac -map 0:v:0 -map 1:a:0 -shortest \"{outputVideoPath}\"";

                var processStartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = ffmpegArgs,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var process = System.Diagnostics.Process.Start(processStartInfo);
                if (process != null)
                {
                    // Optionally read output/error if you want to see ffmpeg progress
                    string ffmpegOutput = await process.StandardError.ReadToEndAsync();
                    await process.WaitForExitAsync();
                    
                    if (process.ExitCode == 0)
                    {
                        Console.WriteLine($"Video successfully compiled to: {Path.GetFullPath(outputVideoPath)}");
                    }
                    else
                    {
                        Console.WriteLine($"FFmpeg failed with exit code {process.ExitCode}.");
                        Console.WriteLine(ffmpegOutput);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"HTTP Request failed: {ex.Message}");
            }
        }

        private static void GetPoints()
        {
            var jsonString = File.ReadAllText("D:\\GitHub\\Israel_Bad_Apple\\Data.txt");
            Points = JsonSerializer.Deserialize<List<Item>>(jsonString);
        }

        public class Item
        {
            public double lat { get; set; }
            public double lng { get; set; }
        }
    }
}
