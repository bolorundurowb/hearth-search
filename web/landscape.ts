import { Component, ElementRef, inject, OnDestroy } from '@angular/core';

@Component({
  selector: 'hearth-landscape',
  template: '<svg id="land" aria-hidden="true" preserveAspectRatio="none"></svg>',
})
export class Landscape implements OnDestroy {
  private observer!: ResizeObserver;
  private host = inject(ElementRef);
  ngAfterViewInit() {
    const land: SVGSVGElement = this.host.nativeElement.querySelector('svg');
    let seed = 17,
      rand = () => (seed = (seed * 16807) % 2147483647) / 2147483647,
      art = '';
    function path(d: string, opacity: number, fill = 'currentColor') {
      art += '<path opacity="' + opacity + '" fill="' + fill + '" d="' + d + '"/>';
    }
    function tree(x: number, y: number, h: number) {
      let d = 'M' + x + ' ' + (y - h);
      for (let side of [1, -1]) {
        d = 'M' + x + ' ' + (y - h);
        for (let j = 1; j <= 7; j++)
          d +=
            'l' +
            side * h * (0.04 + 0.016 * j) +
            ' ' +
            h * 0.17 +
            'l' +
            -side * h * (0.036 + 0.016 * j) +
            ' ' +
            -h * 0.042;
        path(d + 'L' + x + ' ' + y + 'Z', 0.78);
      }
    }
    art += '<circle cx="1080" cy="61" r="45" fill="var(--hearth-accent)" opacity=".48"/>';
    for (let j = 0; j < 4; j++) {
      let d = 'M0 250',
        trees = [];
      for (let x = 0; x <= 1440; x += 4) {
        let y =
          80 +
          j * 40 +
          Math.sin(x * 0.009 + j * 2) * 19 +
          Math.sin(x * 0.023 + j) * 6 +
          Math.sin(x * 0.053 + j) * 3 +
          Math.cos((x - 720) * 0.004) * 32 +
          rand() * 3;
        d += 'L' + x + ' ' + y;
        if (j > 0 && rand() < 0.37) trees.push([x, y + 3, (8 + rand() * rand() * 32) * j * 0.59]);
      }
      art += '<g opacity="' + [0.09, 0.14, 0.21, 0.32][j] + '">';
      path(d + 'L1440 250Z', 1);
      trees.forEach((t) => tree(t[0], t[1], t[2]));
      art += '</g>';
    }
    for (let i = 0; i < 5; i++)
      art +=
        '<path d="M' +
        (830 + i * 31) +
        ' ' +
        (100 - 12 * i + rand() * 24) +
        'q6 -1 10 5q3 -7 10 -8" fill="none" stroke="currentColor" stroke-width="1.7"/>';

    land.innerHTML = art;
    this.observer = new ResizeObserver(() => {
      if (!land.clientWidth) return;
      const w = Math.min(1440, (240 * land.clientWidth) / land.clientHeight);
      land.setAttribute('viewBox', [(1440 - w) * 0.75, 0, w, 240].join(' '));
      const scale = (w * land.clientHeight) / 240 / land.clientWidth;
      land
        .querySelector('circle')!
        .setAttribute('transform', 'translate(1080 61) scale(' + scale + ' 1) translate(-1080 -61)');
    });
    this.observer.observe(land);
  }

  ngOnDestroy() {
    this.observer.disconnect();
  }
}
