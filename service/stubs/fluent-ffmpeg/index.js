// whatsapp-web.js requires fluent-ffmpeg at load time but only calls it to turn
// videos into stickers. The service sends PDFs only, so fail loudly if reached.
function ffmpeg() {
  throw new Error('video stickers are not supported by this service');
}
ffmpeg.setFfmpegPath = () => {};
module.exports = ffmpeg;
