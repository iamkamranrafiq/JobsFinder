import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import {
  DestroyRef,
  Directive,
  ElementRef,
  Renderer2,
  effect,
  inject,
  input,
  output,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Subscription } from 'rxjs';

import { toErrorMessage } from '../http/problem-details';

/**
 * Protected API files cannot be loaded by a plain `<img src>` or `<a href>`: the browser does not send the
 * bearer token (F1.1-AC7). These directives fetch them through HttpClient (so the auth interceptor adds the
 * token) and hand the browser an object URL instead.
 */

/** `<img [appAuthorizedSrc]="'/api/...'">`: shows a protected image. */
@Directive({ selector: 'img[appAuthorizedSrc]' })
export class AuthorizedSrc {
  readonly appAuthorizedSrc = input.required<string>();

  private readonly http = inject(HttpClient);
  private readonly img = inject<ElementRef<HTMLImageElement>>(ElementRef);
  private readonly renderer = inject(Renderer2);
  private objectUrl: string | null = null;
  private request: Subscription | null = null;

  constructor() {
    effect(() => {
      const url = this.appAuthorizedSrc();
      this.request?.unsubscribe();
      this.request = this.http.get(url, { responseType: 'blob' }).subscribe({
        next: (blob) => {
          this.revoke();
          this.objectUrl = URL.createObjectURL(blob);
          this.renderer.setAttribute(this.img.nativeElement, 'src', this.objectUrl);
        },
        error: () => this.renderer.removeAttribute(this.img.nativeElement, 'src'),
      });
    });
    inject(DestroyRef).onDestroy(() => {
      this.request?.unsubscribe();
      this.revoke();
    });
  }

  private revoke(): void {
    if (this.objectUrl) {
      URL.revokeObjectURL(this.objectUrl);
      this.objectUrl = null;
    }
  }
}

export const DOWNLOAD_FAILED_MESSAGE = 'The file could not be downloaded.';

/**
 * `<a [href]="'/api/...'" download appAuthorizedDownload (downloadFailed)="...">`: keeps the API URL in `href`
 * (copyable, and what tests read) but downloads it with the token when clicked. A failed download is reported
 * through `downloadFailed` with the API's message, so the page can show it as an inline alert.
 */
@Directive({
  selector: 'a[appAuthorizedDownload]',
  host: { '(click)': 'onClick($event)' },
})
export class AuthorizedDownload {
  readonly downloadFailed = output<string>();

  private readonly http = inject(HttpClient);
  private readonly anchor = inject<ElementRef<HTMLAnchorElement>>(ElementRef);
  private readonly destroyRef = inject(DestroyRef);
  private destroyed = false;

  constructor() {
    this.destroyRef.onDestroy(() => (this.destroyed = true));
  }

  protected onClick(event: MouseEvent): void {
    const href = this.anchor.nativeElement.getAttribute('href');
    if (!href) {
      return;
    }
    event.preventDefault();
    this.http
      .get(href, { responseType: 'blob', observe: 'response' })
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (response) => {
          if (!response.body) {
            this.downloadFailed.emit(DOWNLOAD_FAILED_MESSAGE);
            return;
          }
          save(response.body, fileName(response.headers.get('Content-Disposition')) ?? 'download');
        },
        // Reading the Blob body is async; the link may be gone by then.
        error: (error: unknown) =>
          void blobErrorMessage(error).then((m) => this.destroyed || this.downloadFailed.emit(m)),
      });
  }
}

/** With `responseType: 'blob'` the problem-details body arrives as a Blob, so it is read before taking its title. */
async function blobErrorMessage(error: unknown): Promise<string> {
  if (error instanceof HttpErrorResponse && error.error instanceof Blob) {
    try {
      const problem = JSON.parse(await error.error.text()) as unknown;
      return toErrorMessage(new HttpErrorResponse({ status: error.status, error: problem }));
    } catch {
      return toErrorMessage(new HttpErrorResponse({ status: error.status, error: null }));
    }
  }
  return toErrorMessage(error);
}

function save(blob: Blob, name: string): void {
  const objectUrl = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = objectUrl;
  link.download = name;
  link.click();
  setTimeout(() => URL.revokeObjectURL(objectUrl), 0);
}

function fileName(contentDisposition: string | null): string | null {
  if (!contentDisposition) {
    return null;
  }
  const utf8 = /filename\*=UTF-8''([^;]+)/i.exec(contentDisposition);
  if (utf8) {
    try {
      return decodeURIComponent(utf8[1]);
    } catch {
      return null;
    }
  }
  return /filename="?([^";]+)"?/i.exec(contentDisposition)?.[1] ?? null;
}
