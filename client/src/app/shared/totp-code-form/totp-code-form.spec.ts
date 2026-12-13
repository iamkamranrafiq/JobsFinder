import { TestBed } from '@angular/core/testing';

import { TotpCodeForm, normaliseTotpCode } from './totp-code-form';

function render() {
  const fixture = TestBed.createComponent(TotpCodeForm);
  fixture.componentRef.setInput('submitLabel', 'Verify');
  fixture.detectChanges();
  const emitted: string[] = [];
  fixture.componentInstance.submitted.subscribe((code) => emitted.push(code));
  const element = fixture.nativeElement as HTMLElement;
  const input = element.querySelector('input')!;
  const submit = (value: string) => {
    input.value = value;
    input.dispatchEvent(new Event('input'));
    element.querySelector('form')!.dispatchEvent(new Event('submit'));
    fixture.detectChanges();
  };
  return { element, input, emitted, submit };
}

describe('TotpCodeForm (F1.1-AC6)', () => {
  it('F1.1-AC6 is a numeric one-time-code field', () => {
    const { input } = render();

    expect(input.getAttribute('autocomplete')).toBe('one-time-code');
    expect(input.getAttribute('inputmode')).toBe('numeric');
  });

  it('F1.1-AC6 emits a 6-digit code, without the spaces apps show', () => {
    const { emitted, submit } = render();

    submit('123 456');

    expect(emitted).toEqual(['123456']);
  });

  it.each(['', '12345', '12a456', '1234567'])('F1.1-AC6 does not send "%s"', (value) => {
    const { emitted, submit, element } = render();

    submit(value);

    expect(emitted).toEqual([]);
    expect(element.querySelector('mat-error')).not.toBeNull();
  });

  it('strips spaces and dashes', () => {
    expect(normaliseTotpCode(' 12-34 56 ')).toBe('123456');
  });
});
