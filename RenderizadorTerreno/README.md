# Renderizador de terreno 0.4.0

Protótipo para o pipeline Built-in do Block Story Steam build 26844523. A projeção do atlas foi reconstruída a partir do bytecode de UBuild/Earth. O shader lê o atlas de textura, os mapas de normais e especular e os dados de face da malha. Os passes ForwardBase, ForwardAdd e ShadowCaster calculam iluminação direta, contribuição de luzes locais e sombras. O protótipo cobre terreno opaco, folhas e plantas de malha cruzada. O vidro dos chunks recebe iluminação com transparência. A água usa o novo shader de superfície. Modelos opacos e transparentes recebem a mesma luz de sol, sombra, tocha e rebote. Partículas permanecem no shader do jogo. O protótipo ainda não replica todos os comportamentos de vento, transição e atmosfera do original.

## Gerar o AssetBundle

Use um Unity Editor 6000.5.6f1 ativo com suporte a Windows x64. Execute Build-Bundle.ps1 com o argumento -UnityEditor apontando para Unity.exe. O bundle sai em UnityProject/BuiltBundles/blockstory-terrain. O build usa StrictMode e registra diagnósticos em unity-assetbundle.log.

## Comparação no jogo

A DLL TerrainRenderer.dll e o arquivo blockstory-terrain devem ficar juntos em BepInEx/plugins/TerrainRenderer. Abra um mundo de teste com uma parede e um pilar.

- F10 alterna o terreno original e o experimental.
- F7 ou F11 coloca ou reposiciona uma tocha fixa à frente da câmera com o renderizador experimental ativo.
- Compare a orientação e a repetição das texturas primeiro. Em seguida, coloque a tocha de modo que o pilar fique entre a luz e a parede e observe a sombra de diferentes ângulos.

Ao voltar para o renderizador original, o plugin restaura os materiais e as configurações e apaga a luz de teste. O plugin de iluminação por vértice fica suspenso durante a comparação.

A DLL e as funções HLSL de projeção do atlas passaram pela compilação independente. O shader ShaderLab completo e sua aparência no mundo ainda precisam ser validados pelo Unity Editor e pelo jogo.




A versão 0.2.3 conecta o shader ao sol do mundo e permite que os chunks opacos projetem e recebam sombras. O F10 mostra o modo ativo na tela. F7 e F11 informam se posicionaram a luz de teste ou se a câmera não estava disponível.

As variantes da vegetação usam o canal alfa do atlas nos passes de iluminação e sombra. O movimento do vento segue uma aproximação com os parâmetros do jogo.


O sol usa a cor e intensidade da luz direcional do jogo. A iluminação direta aquece com o sol baixo, e a contribuição do céu é mais fria. Os brilhos próximos do branco são comprimidos antes da saída para preservar o detalhe do atlas.

As sombras solares usam quatro cascatas estáveis, alcance padrão de 176 blocos e resolução solicitada de 2048, com a primeira cascata curta para manter detalhe perto da câmera. Os dois valores podem ser ajustados em BepInEx/config/blockstory.terrain.renderer.cfg. A tocha de teste tem alcance de 12 blocos.

Quando o sol deixa de iluminar e a lua do jogo está ativa acima do horizonte, ela assume as sombras direcionais. A luz lunar é mais fraca e fria. Os efeitos locais continuam disponíveis.

A transição de sol e lua passa a ser atualizada a cada quadro. Intensidade e altura no horizonte controlam juntos a entrada e a saída da luz direta. O log registra quando a cena passa temporariamente a usar apenas luz ambiente e luzes locais.

O bloom é aplicado à câmera do mundo, junto com feixes solares no ar quando o sol está à frente da câmera. Fora do alcance das sombras geométricas, o shader usa a abertura para o céu gravada na malha. Até oito emissores de bloco próximos recebem luz pontual, escolhidos pela contribuição e não só pela distância. As duas fontes mais fortes projetam sombra. Blocos luminosos sólidos acendem do centro, sem sombra própria. Tochas saem do lado aberto. No raio dessas luzes, da tocha de teste e da luz do equipamento, a luz antiga gravada no vértice sai de cena.

A luz indireta usa a cor média do atlas, inclusive o cinza, e a pintura de cada face em volumes fixos nas coordenadas do mundo. Cada passo perde luz em vez de amplificá-la. A grade fina propaga por oito blocos e a distante por quatro amostras. As páginas cobrem a vizinhança de forma simétrica. O mesmo volume escurece o encontro das paredes. As regiões detalhadas usam amostras por bloco. Cada região distante cobre 48 blocos por eixo com amostras espaçadas em quatro blocos. Os volumes são preenchidos conforme o terreno carrega, e as regiões já calculadas mantêm sua posição ao mover a câmera. A cor e a intensidade da luz direcional são atualizadas a cada quadro. O bloqueio e a direção da rebatida são recalculados em etapas. Colocar ou remover um bloco invalida as páginas em volta. Em BepInEx/config/blockstory.terrain.renderer.cfg, [Luz indireta] Intensidade = 0 desliga a luz rebatida.

A busca dos emissores percorre até 22 blocos a partir da câmera, priorizando os mais próximos. Cada fonte tem alcance de 13 blocos. A próxima varredura começa 0,16 segundo depois de concluir a anterior.

As fontes da água são ancoradas a posições fixas dos blocos e distribuídas numa grade de 4 blocos. A posição do jogador define o orçamento das fontes próximas. A luz de equipamento vem dos atributos do inventário e segue o corpo do jogador. O jogo desativa os atributos de tochas e velas submersas e do tridente fora da água, e o mod aplica essas condições.

A emissão fixa dos líquidos é complementada por uma luz fraca vinculada ao corpo do jogador. A cor é interpolada entre os oito blocos vizinhos. O preenchimento submerso usa uma luz sem mapa de sombras, e a luz do equipamento permanece independente.

A água combina o mapa de ondulações original com ondas em coordenadas de mundo e refração dependente da profundidade. Uma câmera espelhada renderiza o reflexo do cenário para a altura de água detectada, numa textura de até 960 × 600 atualizada até 30 vezes por segundo. Outras alturas usam o reflexo em espaço de tela ou a cor do céu. F10 alterna o conjunto inteiro.

A névoa submersa usa absorção por canal e retroespalhamento com uma curva separada. A busca pela superfície é local e limitada a 48 blocos. Em água coberta ou sem superfície localizada, a neblina segue a distância até a geometria. As ondulações da superfície usam duas direções e reduzem os detalhes finos conforme a distância.

Os feixes solares são integrados em dez amostras ao longo da visão submersa, até a primeira superfície visível. O passe roda com um terço da largura e da altura e é recomposto usando a profundidade para preservar os contornos. A luz perde intensidade por canal no trajeto do sol e no trajeto até a câmera.

O Bliss v2.1.2, edição do shaderpack de Chocapic13, serviu de referência para ondas em várias escalas, dispersão submersa e Fresnel. A implementação do mod usa um campo de ondas próprio compartilhado entre ondulações, feixes e cáusticas. Vista de baixo, a superfície transmite mais da cena acima dentro da janela de Snell.
