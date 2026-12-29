// Whether the browser says it is online; one that cannot say counts as online, so calls are sent.
mergeInto(LibraryManager.library, {
  FlockBrowserIsOnline: function () {
    return navigator.onLine === false ? 0 : 1;
  }
});
