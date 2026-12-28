using CarShow.ApplicationService.Contract.Dtos.CarDto;
using CarShow.ApplicationService.Contract.IService;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CarShow.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class CarController : ControllerBase
    {
        private readonly ICarSErvicce servicce;

        public CarController(ICarSErvicce servicce)
        {
            this.servicce = servicce;
        }
        [HttpGet]
        public async Task<IActionResult> GetAllCars(float? minPrice,float? maxPrice,string? company,int pageSize = 10,int pageNumber = 0, long? companyId = null, long? modelId = null)
        {
            var result = await servicce.GetAllCars(minPrice,maxPrice,company,pageSize,pageNumber,companyId,modelId);
            return Ok(result);
        }

        [HttpGet("filters")]
        public async Task<IActionResult> GetFilters() => Ok(await servicce.GetReferenceFilters());

        [HttpGet("references")]
        public async Task<IActionResult> GetReferenceCars(
            [FromQuery] float? minPrice, [FromQuery] float? maxPrice,
            [FromQuery] string? company, [FromQuery] int pageSize = 10,
            [FromQuery] int pageNumber = 0, [FromQuery] long? companyId = null, [FromQuery] long? modelId = null)
        {
            var result = await servicce.GetPagedReferenceCars(minPrice, maxPrice, company, pageSize, pageNumber, companyId, modelId);
            return Ok(result);
        }

        [HttpGet("references/domestic")]
        public async Task<IActionResult> GetDomesticReferences(float? minPrice, float? maxPrice, string? company, int pageSize = 10, int pageNumber = 0, long? companyId = null, long? modelId = null)
            => Ok(await servicce.GetMarketReferenceCars(true, minPrice, maxPrice, company, pageSize, pageNumber, companyId, modelId));

        [HttpGet("references/foreign")]
        public async Task<IActionResult> GetForeignReferences(float? minPrice, float? maxPrice, string? company, int pageSize = 10, int pageNumber = 0, long? companyId = null, long? modelId = null)
            => Ok(await servicce.GetMarketReferenceCars(false, minPrice, maxPrice, company, pageSize, pageNumber, companyId, modelId));

        [HttpGet("families/{category}")]
        public async Task<IActionResult> GetFamilies(string category)
        {
            if (category is not ("domestic" or "foreign")) return BadRequest();
            return Ok(await servicce.GetReferenceFamilies(category == "domestic"));
        }

        [HttpGet("family-references/{category}")]
        public async Task<IActionResult> GetFamilyReferences(string category, [FromQuery] long[] modelIds, long companyId, int pageSize = 10, int pageNumber = 0, float? minPrice = null, float? maxPrice = null)
        {
            if (category is not ("domestic" or "foreign") || modelIds.Length == 0 || modelIds.Length > 500 || companyId <= 0) return BadRequest();
            return Ok(await servicce.GetFamilyReferences(category == "domestic", modelIds, companyId, pageSize, pageNumber, minPrice, maxPrice));
        }

        [HttpGet("filters/domestic")]
        public async Task<IActionResult> GetDomesticFilters() => Ok(await servicce.GetMarketReferenceFilters(true));

        [HttpGet("filters/foreign")]
        public async Task<IActionResult> GetForeignFilters() => Ok(await servicce.GetMarketReferenceFilters(false));

        [Authorize(Roles = "Admin")]
        [HttpPost]
        public async Task<IActionResult> CreateCar([FromForm] CreateCarDto dto)
        {
            var result = await servicce.CreateCar(dto);
            return Ok(result);
        }
        [Authorize(Roles = "Admin")]
        [HttpPatch]
        public async Task<IActionResult> UpdateCar([FromForm] UpdateCarDto dto)
        {
            var result = await servicce.UpdateCar(dto);
            return Ok(result);
        }
        [Authorize(Roles = "Admin")]
        [HttpPut("{id:long}/image")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(9 * 1024 * 1024)]
        public async Task<IActionResult> UpdateCarImage(long id, IFormFile image, CancellationToken cancellationToken)
        {
            if (image.Length < 12 || image.Length > 8 * 1024 * 1024)
                return BadRequest("Choose a JPEG, PNG, or WebP image under 8 MB.");

            var header = new byte[12];
            await using (var stream = image.OpenReadStream())
                await stream.ReadExactlyAsync(header, cancellationToken);

            var extension = header switch
            {
                [0xff, 0xd8, 0xff, ..] => ".jpg",
                [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..] => ".png",
                [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50] => ".webp",
                _ => null
            };
            if (extension is null)
                return BadRequest("Unsupported image format.");

            var path = await servicce.UpdateCarImage(id, image, extension, cancellationToken);
            return path is null ? NotFound() : Ok(new { imageName = path });
        }

        [Authorize(Roles = "Admin")]
        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteCar(long id)
        {
           var result = await servicce.DeleteCar(id);
            return Ok(result);
        }
        [HttpGet("GetCarDetail/{carId}")] // حذف /{carId} از اینجا
        public async Task<IActionResult> GetCarDetail(long carId) // اضافه کردن FromQuery
        {
            var result = await servicce.GetCarDetail(carId);
            return result.IsSuccess ? Ok(result) : NotFound(result);
        }



    }
}
