import { HttpClient } from '@angular/common/http';
import { DestroyRef, Directive, ElementRef, Renderer2, effect, inject, input } from '@angular/core';
import { Subscription } from 'rxjs';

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

/**
 * `<a [href]="'/api/...'" download appAuthorizedDownload>`: keeps the API URL in `href` (copyable, and what
 * tests read) but downloads it with the token when clicked.
 */
@Directive({
  selector: 'a[appAuthorizedDownload]',
  host: { '(click)': 'onClick($event)' },
})
export class AuthorizedDownload {
  private readonly http = inject(HttpClient);
  private readonly anchor = inject<ElementRef<HTMLAnchorElement>>(ElementRef);

  protected onClick(event: MouseEvent): void {
    const href = this.anchor.nativeElement.getAttribute('href');
    if (!href) {
      return;
    }
    event.preventDefault();
    this.http.get(href, { responseType: 'blob', observe: 'response' }).subscribe((response) => {
      const objectUrl = URL.createObjectURL(response.body!);
      const link = document.createElement('a');
      link.href = objectUrl;
      link.download = fileName(response.headers.get('Content-Disposition')) ?? 'download';
      link.click();
      setTimeout(() => URL.revokeObjectURL(objectUrl), 0);
    });
  }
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
