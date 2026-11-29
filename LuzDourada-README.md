# Luz Dourada para Block Story

Protótipo de pós-processamento SDR para ReShade. Aquece as áreas claras, deixa as sombras um pouco mais frias e espalha um brilho curto em volta de pixels intensos. O efeito é configurável em Warmth, Bloom e Contrast.

1. Instale o [ReShade](https://reshade.me/) para `Block Story.exe`, selecionando a API usada pelo jogo.
2. Abra o jogo e pressione Home. Em Settings, inclua a pasta deste projeto em Effect Search Paths. Em Home, clique em Reload.
3. Abra `LuzDourada.ini` pelo seletor de presets e confira se BlockStoryGoldenLight está ativo.

Alterne o efeito na caixa ao lado do nome para comparar a mesma cena. Como o shader usa o quadro final, ele também pode afetar o HUD. O brilho responde à intensidade dos pixels, incluindo céu e elementos claros da interface. A compilação e a aparência ainda precisam ser conferidas no jogo.
