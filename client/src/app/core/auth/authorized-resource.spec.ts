import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { SESSION_STORAGE_KEY } from './auth.model';
import { authInterceptor } from './auth.interceptor';
import { AuthorizedDownload, DOWNLOAD_FAILED_MESSAGE } from './authorized-resource';

@Component({
  imports: [AuthorizedDownload],
  template: `
    @if (shown()) {
      <a
        href="/api/cv/doc-1/file"
        download
        appAuthorizedDownload
        (downloadFailed)="failures.push($event)"
        >Download original</a
      >
    }
  `,
})
class Host {
  readonly shown = signal(true);
  readonly failures: string[] = [];
}

function setup() {
  localStorage.setItem(
    SESSION_STORAGE_KEY,
    JSON.stringify({
      accessToken: 'token-1',
      expiresAt: new Date(Date.now() + 60_000).toISOString(),
      user: { id: 'u', tenantId: 't', email: 'ada@example.com' },
    }),
  );
  TestBed.configureTestingModule({
    imports: [Host],
    providers: [
      provideRouter([]),
      provideHttpClient(withInterceptors([authInterceptor])),
      provideHttpClientTesting(),
    ],
  });
  const fixture = TestBed.createComponent(Host);
  fixture.detectChanges();
  const link = (fixture.nativeElement as HTMLElement).querySelector('a')!;
  return { fixture, link, backend: TestBed.inject(HttpTestingController) };
}

function click(link: HTMLAnchorElement): MouseEvent {
  const event = new MouseEvent('click', { bubbles: true, cancelable: true });
  link.dispatchEvent(event);
  return event;
}

describe('AuthorizedDownload', () => {
  const saved: { href: string; download: string }[] = [];

  beforeEach(() => {
    localStorage.clear();
    saved.length = 0;
    URL.createObjectURL = vi.fn(() => 'blob:file-1');
    URL.revokeObjectURL = vi.fn();
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (
      this: HTMLAnchorElement,
    ) {
      saved.push({ href: this.href, download: this.download });
    });
  });

  afterEach(() => vi.restoreAllMocks());

  it('F1.1-AC7 downloads the file with the bearer token and its own file name', () => {
    const { link, backend, fixture } = setup();

    const event = click(link);
    const request = backend.expectOne('/api/cv/doc-1/file');
    expect(request.request.headers.get('Authorization')).toBe('Bearer token-1');
    request.flush(new Blob(['%PDF']), {
      headers: {
        'Content-Disposition': `attachment; filename="ada.pdf"; filename*=UTF-8''ada%20cv.pdf`,
      },
    });

    expect(event.defaultPrevented).toBe(true);
    expect(saved).toEqual([{ href: 'blob:file-1', download: 'ada cv.pdf' }]);
    expect(fixture.componentInstance.failures).toEqual([]);
  });

  it('F1.1-AC7 a failed download is reported with the API message and saves nothing', async () => {
    const { link, backend, fixture } = setup();

    click(link);
    // With responseType 'blob' the problem details arrive as a Blob.
    backend
      .expectOne('/api/cv/doc-1/file')
      .flush(
        new Blob([JSON.stringify({ title: 'The CV was not found.' })], {
          type: 'application/problem+json',
        }),
        {
          status: 404,
          statusText: 'Not Found',
        },
      );

    await vi.waitFor(() =>
      expect(fixture.componentInstance.failures).toEqual(['The CV was not found.']),
    );
    expect(saved).toEqual([]);
  });

  it('a network failure is reported too', async () => {
    const { link, backend, fixture } = setup();

    click(link);
    backend.expectOne('/api/cv/doc-1/file').error(new ProgressEvent('error'));

    await vi.waitFor(() =>
      expect(fixture.componentInstance.failures).toEqual(['Cannot reach the server.']),
    );
  });

  it('an empty response is reported as a failed download', () => {
    const { link, backend, fixture } = setup();

    click(link);
    backend.expectOne('/api/cv/doc-1/file').flush(null);

    expect(fixture.componentInstance.failures).toEqual([DOWNLOAD_FAILED_MESSAGE]);
  });

  it('stops the download when the link is removed before the file arrives', () => {
    const { link, backend, fixture } = setup();

    click(link);
    const request = backend.expectOne('/api/cv/doc-1/file');
    fixture.componentInstance.shown.set(false);
    fixture.detectChanges();

    expect(request.cancelled).toBe(true);
    expect(saved).toEqual([]);
  });
});
