using EReceiptMiddleware.DTO;
using System.Threading.Tasks;

namespace submitServWinCASH.IRepository.ETA
{
    public interface IEReceiptToolsService
    {
        Task<GenerateUuidResponseDto> GenerateUuidFromJson(string jsonPayload);
        Task<GenerateQrCodeResponseDto> GenerateQrCode(string receipt);
    }
}
