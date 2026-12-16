using MangaHub.Core.Dto;
namespace MangaHub.Web.API.Services;

public sealed class ExtractionApiService(ApiHttpClient api)
{
    const string Root = "/api/admin/text-extraction";
    public Task<LabState?> State() => api.GetAsync<LabState>(Root);
    public Task<ApiCallResult<TranslationBatch>> Translate(TranslationRequest request) =>
        api.SendWithResultAsync<TranslationRequest, TranslationBatch>(HttpMethod.Post, Root + "/translate", request);
    public Task<LabPreview?> Page(Guid chapter, int index) => api.GetAsync<LabPreview>($"{Root}/page/{chapter}/{index}");
    public Task<LabRun?> Run() => api.GetAsync<LabRun>(Root + "/run");
    public Task<ApiCallResult<LabRun>> Start(LabRequest request) =>
        api.SendWithResultAsync<LabRequest, LabRun>(HttpMethod.Post, Root + "/run", request);
    public Task<bool> Cancel(Guid id) => api.SendAsync<Guid, bool>(HttpMethod.Post, Root + "/cancel", id);
    public Task<ApiCallResult<bool>> Save(LabReference reference) =>
        api.SendWithResultAsync<LabReference, bool>(HttpMethod.Post, Root + "/reference", reference);
    public Task<bool> Remove(LabPage page) => api.SendAsync<LabPage, bool>(HttpMethod.Post, Root + "/remove", page);
}
