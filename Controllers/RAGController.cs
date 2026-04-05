using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LearnEmbbedingAPI.Controllers
{
    [ApiController]
    [Route("api/rag")]
    public class RagController : ControllerBase
    {
        private readonly RagService _ragService;
        private readonly JobSearchService _jobSearchService;

        public RagController(RagService ragService, JobSearchService jobSearchService)
        {
            _ragService = ragService;
            _jobSearchService = jobSearchService;
        }

        // Upload & process PDF
        [HttpPost("upload")]
        public async Task<IActionResult> Upload( IFormFile file)
        {
            if (file == null || file.Length == 0)
                return BadRequest(new { message = "No file uploaded." });

            // Save file temporarily
            var filePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}_{Path.GetFileName(file.FileName)}");

            await using (var stream = new FileStream(filePath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            try
            {
                var documentId = await _ragService.ProcessDocument(filePath, file.FileName, file.ContentType ?? "application/pdf");
                return Ok(new
                {
                    message = "Document processed successfully.",
                    documentId,
                    fileName = file.FileName
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            finally
            {
                if (System.IO.File.Exists(filePath))
                {
                    System.IO.File.Delete(filePath);
                }
            }
        }

        // Ask question
        [HttpGet("ask")]
        public async Task<IActionResult> Ask([FromQuery] string question)
        {
            if (string.IsNullOrWhiteSpace(question))
            {
                return BadRequest(new { message = "Question is required." });
            }

            try
            {
                var result = await _ragService.Ask(question);
                return Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        [HttpGet("jobs/search")]
        public async Task<IActionResult> SearchJobs(
            [FromQuery] string location,
            [FromQuery] int? documentId,
            [FromQuery] string? keywords,
            [FromQuery] int page = 1)
        {
            if (string.IsNullOrWhiteSpace(location))
            {
                return BadRequest(new { message = "Location is required." });
            }

            try
            {
                var result = await _jobSearchService.SearchJobsAsync(location, documentId, keywords, page);
                return Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }
    }
}
